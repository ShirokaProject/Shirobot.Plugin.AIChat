using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.Tools.Skills;
using ShiroBot.SDK.Config;
using Tomlyn;
using Tomlyn.Model;

internal static class ConfigSurfaceChecks
{
    private static readonly TomlSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static string Template => (string)typeof(AiChatPlugin)
        .GetField("DefaultConfigTemplate", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    private static readonly (Type Type, string Section, string[] Properties)[] Removed =
    [
        (typeof(HistorySection), "history", ["IdleCompactTokens", "IdleCompactKeepTokens", "ArchiveSearchMaxResults", "ArchiveSearchMaxChars"]),
        (typeof(ResourcesSection), "resources", ["MaxInlineTextBytes", "MaxFileExcerptChars", "InlineTextExtensions", "RecursiveDepth"]),
        (typeof(BehaviourSection), "behaviour", ["ForwardNodeMaxChars"]),
        (typeof(ToolUseSection), "tool_use", ["Context"]),
        (typeof(TavilySection), "tool_use.tavily", ["MaxResults"]),
        (typeof(HttpFetchSection), "tool_use.http_fetch", ["RetryAttempts", "RetryDelayMs", "MaxBytes", "MaxTextChars", "SummaryInputChars", "ExtractImages"]),
        (typeof(MemoryToolSection), "tool_use.memory", ["MaxEntryChars"])
    ];

    public static void Run()
    {
        RemovedFieldsStayOutOfConfig();
        LegacyConfigUsesBuiltInPolicies();
        UsefulSettingsSurviveRoundTrip();
        TavilyListsReadLegacyStringsAndSaveArrays();
        TavilyLegacyConfigMigratesForDashboard();
        HiddenSkillsStillMigrate();
        SizeSettingsUseMbAndKeepLegacyLimits();
        SizeMigrationRunsBeforeDefaultsAndOnlyOnce();
        Console.WriteLine("PASS: configuration drops 23 tuning fields, ignores legacy overrides, retains built-in policies and preserves useful settings");
        Console.WriteLine("PASS: Tavily legacy strings and key lists save as arrays; hidden legacy skills still migrate");
        Console.WriteLine("PASS: size settings use MB, preserve legacy byte limits and migrate before host defaults without repeated writes");
    }

    public static void PublishedConfigLoadsWithHostSerializer(string path)
    {
        var context = new AssemblyLoadContext("aichat-published-config-" + Guid.NewGuid(), isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(path));
            var configType = assembly.GetType(typeof(PluginConfig).FullName!, throwOnError: true)!;
            var config = TomlSerializer.Deserialize("""
                [tool_use.tavily]
                api_key = "first,second"
                search_depth = "advanced"
                [skills]
                enabled = false
                [resources]
                max_audio_bytes = 83886080
                max_video_mb = 40.5
                max_image_bytes = 83886080
                [tool_use.http_fetch]
                max_file_mb = 1.5
                """, configType, Options)!;
            var saved = TomlSerializer.Serialize(config, configType, Options);
            var table = TomlSerializer.Deserialize<TomlTable>(saved)!;
            var search = (TomlTable)((TomlTable)table["tool_use"]!)["tavily"]!;
            Check(search["api_key"] is TomlArray keys && keys.Cast<string>().SequenceEqual(["first", "second"]) &&
                !table.ContainsKey("skills"), "The actual published DLL must share the host TOML attributes for lists and hidden skills.");
            var skills = configType.GetProperty("Skills", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(config)!;
            Check(!(bool)skills.GetType().GetProperty("Enabled")!.GetValue(skills)!, "Published legacy skill flags must still load.");
            var resources = (TomlTable)table["resources"]!;
            var http = (TomlTable)((TomlTable)table["tool_use"]!)["http_fetch"]!;
            Check(Convert.ToDecimal(resources["max_audio_mb"]) == 80m && Convert.ToDecimal(resources["max_video_mb"]) == 40.5m &&
                Convert.ToDecimal(resources["max_image_mb"]) == 80m && Convert.ToDecimal(http["max_file_mb"]) == 1.5m &&
                !resources.ContainsKey("max_audio_bytes") && !http.ContainsKey("max_file_bytes"),
                "Published config must convert legacy limits and serialize only MB settings with decimal values intact.");
            using var page = new StreamReader(assembly.GetManifestResourceStream("web/skills/index.html")!);
            var html = page.ReadToEnd();
            Check(html.Contains("<title>自定义Skill</title>") && html.Contains("<h1>自定义Skill</h1>"),
                "Published skill page must show the requested title.");
        }
        finally { context.Unload(); }
        Console.WriteLine("PASS: PublishedConfigLoadsWithHostSerializer (packaged DLL, host TOML attributes, legacy values and Skill title)");
    }

    private static bool Contains(TomlTable root, string path)
    {
        object? current = root;
        foreach (var key in path.Split('.'))
        {
            if (current is not TomlTable table || !table.TryGetValue(key, out current)) return false;
        }
        return true;
    }

    private static void SizeSettingsUseMbAndKeepLegacyLimits()
    {
        foreach (var bytes in new long[] { 1, 1024, 10_000_001, 30_000_000, 83_886_080 })
        {
            var config = TomlSerializer.Deserialize<PluginConfig>($"""
                [resources]
                max_audio_bytes = {bytes}
                max_video_bytes = {bytes}
                max_image_bytes = {bytes}
                [tool_use.http_fetch]
                max_file_bytes = {bytes}
                """, Options)!;
            var saved = TomlSerializer.Serialize(config, Options);
            var restored = TomlSerializer.Deserialize<PluginConfig>(saved, Options)!;
            Check(restored.Resources.MaxAudioBytes == bytes && restored.Resources.MaxVideoBytes == bytes &&
                restored.Resources.MaxImageBytes == bytes && restored.ToolUse.HttpFetch.MaxFileBytes == bytes,
                "Legacy limits, including fractional MB, must retain their exact byte count after saving and reloading.");
            Check(!saved.Contains("max_audio_bytes") && !saved.Contains("max_video_bytes") && !saved.Contains("max_image_bytes") &&
                !saved.Contains("max_file_bytes"), "Serialized config must expose only the new MB fields.");
        }
        foreach (var fields in new[]
        {
            "max_image_bytes = 83886080\nmax_image_mb = 1.5",
            "max_image_mb = 1.5\nmax_image_bytes = 83886080"
        })
        {
            var config = TomlSerializer.Deserialize<PluginConfig>("[resources]\n" + fields, Options)!;
            Check(config.Resources.MaxImageBytes == 1_572_864,
                "A user-edited MB setting must override an old byte setting regardless of TOML property order.");
        }
        var defaults = TomlSerializer.Deserialize<PluginConfig>(Template, Options)!;
        Check(defaults.Resources is { MaxAudioMb: 10, MaxVideoMb: 16, MaxImageMb: 8 } && defaults.ToolUse.HttpFetch.MaxFileMb == 20,
            "New installations must show simple whole-MB defaults.");
        foreach (var type in new[] { typeof(ResourcesSection), typeof(HttpFetchSection) })
            Check(!type.GetProperties().Any(property => property.Name.EndsWith("Bytes")), "Dashboard must not show byte-size fields.");
    }

    private static void SizeMigrationRunsBeforeDefaultsAndOnlyOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-size-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "config.toml");
        var writes = new List<string>();
        var context = DispatchProxy.Create<IConfigContext, TestProxy>();
        ((TestProxy)(object)context).Call = (method, args) => method.Name switch
        {
            "get_ConfigPath" => path,
            "SetValue" => Set((string)args![0]!, args[1]!),
            _ => throw new Exception("Migration must run before loading defaults: " + method.Name)
        };
        object? Set(string key, object value)
        {
            writes.Add(key);
            var table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path))!;
            var parts = key.Split('.');
            var target = table;
            foreach (var part in parts[..^1]) target = (TomlTable)target[part]!;
            target[parts[^1]] = value;
            File.WriteAllText(path, TomlSerializer.Serialize(table));
            return null;
        }
        try
        {
            File.WriteAllText(path, """
                [resources]
                max_audio_bytes = 83886080
                max_video_bytes = 83886080
                max_image_bytes = 83886080
                max_audio_seconds = 600
                [tool_use.http_fetch]
                max_file_bytes = 20000000
                timeout_seconds = 41
                """);
            AiChatPlugin.MigrateSizeConfig(context);
            var config = TomlSerializer.Deserialize<PluginConfig>(File.ReadAllText(path), Options)!;
            Check(config.Resources is { MaxAudioMb: 80, MaxVideoMb: 80, MaxImageMb: 80, MaxAudioSeconds: 600 } &&
                config.ToolUse.HttpFetch is { MaxFileMb: 20, TimeoutSeconds: 41 } && writes.Count == 4,
                "Migration must preserve 80 MB custom media limits and unrelated settings before host defaults are merged.");
            AiChatPlugin.MigrateSizeConfig(context);
            Check(writes.Count == 4, "Migration must not rewrite existing MB settings or cause a config reload loop.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void TavilyListsReadLegacyStringsAndSaveArrays()
    {
        foreach (var (literal, expected) in new (string, string[])[]
        {
            ("\"\"", []), ("\"one\"", ["one"]),
            ("\" one, two;one\\nthree \"", ["one", "two", "three"]),
            ("[]", []), ("[\" one \", \"two\", \"one\", \"\"]", ["one", "two"])
        })
        {
            var config = TomlSerializer.Deserialize<PluginConfig>($"[tool_use.tavily]\napi_key = {literal}\nsearch_depth = \"advanced\"", Options)!;
            Check(config.ToolUse.Tavily.ApiKeys.SequenceEqual(expected) && config.ToolUse.Tavily.SearchDepth == "advanced",
                "Both legacy strings and lists must preserve keys and the following TOML field.");
            var saved = TomlSerializer.Serialize(config, Options);
            var table = TomlSerializer.Deserialize<TomlTable>(saved)!;
            var keys = ((TomlTable)((TomlTable)table["tool_use"]!)["tavily"]!)["api_key"] as TomlArray;
            Check(keys is not null && keys.Cast<string>().SequenceEqual(expected), "Saving must convert old strings to a real key list.");
            Check(TomlSerializer.Deserialize<PluginConfig>(saved, Options)!.ToolUse.Tavily.ApiKeys.SequenceEqual(expected),
                "Saved key lists must load without losing key order.");
        }
        foreach (var literal in new[] { "123", "[\"valid\", 123]" })
        {
            try
            {
                TomlSerializer.Deserialize<PluginConfig>($"[tool_use.tavily]\napi_key = {literal}", Options);
                throw new Exception("Non-string Tavily keys must be rejected.");
            }
            catch (TomlException) { }
        }
    }

    private static void HiddenSkillsStillMigrate()
    {
        const string legacy = """
            [skills]
            enabled = false
            [[skills.entries]]
            name = "legacy-skill"
            description = "use when checking migration"
            instructions = "preserve the instructions"
            enabled = false
            """;
        var config = TomlSerializer.Deserialize<PluginConfig>(legacy, Options)!;
        Check(!config.Skills.Enabled && config.Skills.Entries is [{ Name: "legacy-skill", Enabled: false }],
            "Hiding the old tab must preserve legacy skills and their enabled states when loading.");
        Check(typeof(PluginConfig).GetProperty("Skills") is null &&
            !TomlSerializer.Deserialize<TomlTable>(TomlSerializer.Serialize(config, Options))!.ContainsKey("skills") &&
            !TomlSerializer.Deserialize<TomlTable>(Template)!.ContainsKey("skills"),
            "The old skill section must stay out of Dashboard metadata, new config and serialized config.");
        var root = Path.Combine(Path.GetTempPath(), "aichat-hidden-skills-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SkillStore(root);
            Check(store.MigrateLegacy(config.Skills.Entries) == 1 && store.Get("legacy-skill") is
                { Instructions: "preserve the instructions", Enabled: false }, "Hidden legacy entries must still migrate to the Skill page storage.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void TavilyLegacyConfigMigratesForDashboard()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-key-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "config.toml");
        var writes = new List<(string Path, string[] Keys)>();
        var context = DispatchProxy.Create<IConfigContext, TestProxy>();
        ((TestProxy)(object)context).Call = (method, args) => method.Name switch
        {
            "get_ConfigPath" => path,
            "SetValue" => Save((string)args![0]!, (string[])args[1]!),
            _ => throw new Exception("Unexpected config operation: " + method.Name)
        };
        object? Save(string key, string[] keys) { writes.Add((key, keys)); return null; }
        try
        {
            File.WriteAllText(path, "[tool_use.tavily]\napi_key = \"first,second\"\nsearch_depth = \"advanced\"");
            var config = TomlSerializer.Deserialize<PluginConfig>(File.ReadAllText(path), Options)!;
            AiChatPlugin.MigrateTavilyKeyConfig(context, config);
            Check(writes is [{ Path: "tool_use.tavily.api_key" }] && writes[0].Keys.SequenceEqual(["first", "second"]),
                "Startup migration must update exactly the existing key field with ordered list values for Dashboard.");
            File.WriteAllText(path, TomlSerializer.Serialize(config, Options));
            AiChatPlugin.MigrateTavilyKeyConfig(context, config);
            Check(writes.Count == 1, "Already-migrated lists must not cause repeated writes or config-reload loops.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RemovedFieldsStayOutOfConfig()
    {
        var config = new PluginConfig();
        var serialized = TomlSerializer.Serialize(config, Options);
        var template = TomlSerializer.Deserialize<TomlTable>(Template)!;
        var saved = TomlSerializer.Deserialize<TomlTable>(serialized)!;
        using var json = JsonDocument.Parse(ShiroBot.AiChatPlugin.PluginJson.Serialize(config, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            TypeInfoResolver = ShiroBot.AiChatPlugin.PluginJson.Resolver
        }));
        foreach (var (type, section, properties) in Removed)
            foreach (var property in properties)
            {
                var key = section + "." + JsonNamingPolicy.SnakeCaseLower.ConvertName(property);
                Check(type.GetProperty(property) is null, $"Dashboard must not expose {key} as a public property.");
                Check(!Contains(template, key) && !Contains(saved, key), $"Default template and saved TOML must omit {key}.");
                var node = json.RootElement;
                foreach (var part in section.Split('.'))
                    node = node.GetProperty(part);
                Check(!node.TryGetProperty(JsonNamingPolicy.SnakeCaseLower.ConvertName(property), out _), $"Dashboard JSON must omit {key}.");
            }
        var defaults = TomlSerializer.Deserialize<PluginConfig>(Template, Options)!;
        Check(defaults.History is { IdleCompactTokens: 80000, IdleCompactKeepTokens: 24000,
            ArchiveSearchMaxResults: 30, ArchiveSearchMaxChars: 20000 } &&
            defaults.Resources is { MaxInlineTextBytes: 524288, MaxFileExcerptChars: 16000, RecursiveDepth: 3 },
            "The reduced template must retain the original internal limits.");
    }

    private static void LegacyConfigUsesBuiltInPolicies()
    {
        var config = TomlSerializer.Deserialize<PluginConfig>("""
            [history]
            idle_compact_tokens = 1
            idle_compact_keep_tokens = 1
            archive_search_max_results = 1
            archive_search_max_chars = 1
            [resources]
            max_inline_text_bytes = 1
            max_file_excerpt_chars = 1
            inline_text_extensions = ["unsupported"]
            recursive_depth = 0
            [behaviour]
            forward_node_max_chars = 1
            [tool_use.context]
            enabled = false
            clear_after_chars = 1
            keep_recent_results = 1
            clear_at_least_chars = 0
            compact_after_chars = 0
            long_task_max_rounds = 1
            [tool_use.tavily]
            max_results = 1
            [tool_use.http_fetch]
            enabled = false
            retry_attempts = 1
            retry_delay_ms = 0
            max_bytes = 1
            max_text_chars = 1
            summary_input_chars = 1
            extract_images = false
            [tool_use.memory]
            max_entry_chars = 1
            """, Options)!;
        Check(config.History is { IdleCompactTokens: 80000, IdleCompactKeepTokens: 24000,
            ArchiveSearchMaxResults: 30, ArchiveSearchMaxChars: 20000 }, "Legacy history knobs must not override the built-in policy.");
        Check(config.Resources is { MaxInlineTextBytes: 524288, MaxFileExcerptChars: 16000, RecursiveDepth: 3 } &&
            config.Resources.InlineTextExtensions.Contains("cs") && !config.Resources.InlineTextExtensions.Contains("unsupported"),
            "Legacy resource knobs must not disable file parsing or override the built-in limits.");
        Check(config.Behaviour.ForwardNodeMaxChars == 600 && config.ToolUse.Tavily.MaxResults == 5 && config.ToolUse.Memory.MaxEntryChars == 200,
            "Legacy reply, search and memory knobs must fall back to the built-in defaults.");
        Check(config.ToolUse.HttpFetch is { Enabled: false, RetryAttempts: 3, RetryDelayMs: 800, MaxBytes: 524288,
            MaxTextChars: 12000, SummaryInputChars: 40000, ExtractImages: true },
            "Removed HTTP knobs must be ignored while preserving the HTTP enable switch.");
        using var registry = ChatToolRegistry.Create(config);
        Check(registry.ContextOptions == new ToolContextOptions(ContextTokens: config.History.MaxTokens),
            "Old tool_use.context values must not disable clearing, compaction or the long-task policy.");
    }

    private static void UsefulSettingsSurviveRoundTrip()
    {
        var config = TomlSerializer.Deserialize<PluginConfig>("""
            [default]
            model = "custom"
            max_output_tokens = 8192
            [history]
            max_tokens = 64000
            idle_compact_minutes = 0
            archive_retention_days = 7
            [resources]
            max_audio_bytes = 83886080
            max_audio_seconds = 600
            max_video_bytes = 83886080
            max_image_bytes = 83886080
            audio_ffmpeg_path = "/custom/ffmpeg"
            [permissions]
            clear_admin_only = false
            [tool_use]
            max_rounds = 0
            max_parallel_calls = 2
            [tool_use.http_fetch]
            timeout_seconds = 41
            max_file_bytes = 30000000
            summarize_long_text = false
            [tool_use.timer_tool]
            max_deliveries_per_day = 12
            [tool_use.memory]
            max_entries = 70
            """, Options)!;
        var restored = TomlSerializer.Deserialize<PluginConfig>(TomlSerializer.Serialize(config, Options), Options)!;
        Check(restored.Default is { Model: "custom", MaxOutputTokens: 8192 } && restored.History is
            { MaxTokens: 64000, IdleCompactMinutes: 0, ArchiveRetentionDays: 7 } && !restored.Permissions.ClearAdminOnly,
            "Model, cost, retention and permission settings must remain configurable.");
        Check(restored.Resources is { MaxAudioBytes: 83886080, MaxAudioSeconds: 600, MaxVideoBytes: 83886080,
            MaxImageBytes: 83886080, AudioFfmpegPath: "/custom/ffmpeg" }, "Customized media limits and FFmpeg path must survive a save.");
        Check(restored.ToolUse is { MaxRounds: 0, MaxParallelCalls: 2 } && restored.ToolUse.HttpFetch is
            { TimeoutSeconds: 41, MaxFileBytes: 30000000, SummarizeLongText: false } &&
            restored.ToolUse.TimerTool.MaxDeliveriesPerDay == 12 && restored.ToolUse.Memory.MaxEntries == 70,
            "Tool budget, HTTP, timer anti-spam and memory capacity settings must survive a save.");
    }
}
