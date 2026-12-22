using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.Tools.Memory;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.UserState;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Plugin;
using PluginJson = ShiroBot.AiChatPlugin.PluginJson;
using Tomlyn;
using ShiroBot.AiChatPlugin.Tools.Web;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static void Set(AiChatPlugin plugin, string field, object value) =>
    typeof(AiChatPlugin).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, value);
static object Invoke(AiChatPlugin plugin, string method, params object[] args) =>
    typeof(AiChatPlugin).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(plugin, args)!;
static OpenAiClient Client(StubHandler handler)
{
    var client = new OpenAiClient(10, "");
    var clients = (Dictionary<string, HttpClient>)typeof(OpenAiClient)
        .GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
    clients["https://example.invalid/v1"] = new HttpClient(handler);
    return client;
}
static ModelEntry Model(string name) => new()
{
    Name = name, BaseUrl = "https://example.invalid/v1", ApiKey = "test"
};
static string Completion(string text) => JsonSerializer.Serialize(new
{
    choices = new[] { new { message = new { role = "assistant", content = text } } }
});

if (args.Contains("--plugin-files-offline")) { await PluginFilesChecks.RoundTripAndIsolationAsync(); return; }

if (args.Contains("--execution-model-offline")) { await ToolExecutionChecks.RunAsync(); return; }

if (args.Contains("--cache-stability-offline")) { await CacheStabilityChecks.RunAsync(); return; }

if (args.Contains("--plugin-tools-offline")) { await PluginServiceChecks.RunAsync(); await PluginFilesChecks.RoundTripAndIsolationAsync(); return; }

if (args.Contains("--playground-live")) { await PlaygroundLiveChecks.RunAsync(args); return; }

if (args.Contains("--mcp-files-offline")) { await McpFilesChecks.RunAsync(); return; }

if (args.Contains("--mcp-files-live")) { await McpFilesChecks.LiveSandboxAsync(args[^1]); return; }

if (args.Contains("--mcp-offline")) { await McpChecks.RunAsync(); await McpLeaseChecks.RunAsync(); return; }

if (args.Contains("--provider-models-offline")) { await ProviderModelChecks.RunAsync(); return; }

if (args.Contains("--audio-input-offline")) { await AudioInputChecks.RunAsync(); return; }

if (args.Contains("--audio-ffmpeg-offline")) { await AudioInputChecks.FfmpegConversionAsync(); return; }

if (args.Contains("--video-input-offline")) { await VideoInputChecks.RunAsync(); return; }

if (args.Contains("--media-input-live")) { await VideoInputChecks.LiveAsync(); return; }

if (args.Contains("--proactive-judge-offline")) { await ProactiveJudgeChecks.RunAsync(); return; }

if (args.Contains("--conversation-tools-offline")) { await ConversationToolChecks.RunAsync(); return; }

if (args.Contains("--upstream-completion-offline")) { await UpstreamCompletionChecks.RunAsync(); await RichReplyChecks.RunAsync(); await UsageChecks.RunAsync(); return; }

if (args.Contains("--reply-modes-offline")) { await ReplyModeChecks.RunAsync(); return; }

if (args.Contains("--reference-image-offline")) { await ReferenceImageChecks.RunAsync(); return; }

if (args.Contains("--image-retry-offline")) { await ImageRetryChecks.RunAsync(); return; }

if (args.Contains("--image-command-offline")) { await ImageCommandChecks.RunAsync(); return; }

if (args.Contains("--downloads-offline")) { await DownloadedFilesChecks.RunAsync(); return; }

if (args.Contains("--http-methods-offline")) { await HttpMethodsChecks.RunAsync(); await FetchTimerChecks.RunAsync(); return; }

if (args.Contains("--group-context-offline"))
{
    var groupPlugin = new AiChatPlugin();
    var masterConfig = new PluginConfig();
    Set(groupPlugin, "_config", masterConfig);
    var groupContext = DispatchProxy.Create<IBotContext, TestProxy>();
    ((TestProxy)(object)groupContext).Call = (method, values) => method.Name == "IsOwner"
        ? values![0] is UserReference user && user.InstanceId == "qq-main" && user.UserId == "123"
        : throw new NotSupportedException(method.Name);
    typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(groupPlugin, groupContext);
    var sender = new User("123") { Name = "Alice" };
    var groupMessage = new MessageEvent { Platform = "qq", InstanceId = "qq-main", SelfId = "bot", MessageId = "m7",
        Channel = Channel.Group("g"), Sender = sender, Member = new Member(sender) { Role = MemberRole.Owner },
        Timestamp = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero), Segments = [new TextSegment("hello")] };
    string Format(MessageEvent value) => (string)Invoke(groupPlugin, "FormatGroupLine", value, "Bot");
    var line = Format(groupMessage);
    Check(line.StartsWith("[消息 m7] [Master] [群主] ") && line.EndsWith("Alice(123): hello"), "Owner and QQ group owner tags must precede the timestamp, with groupMessage and user IDs.");
    Check(Format(groupMessage with { InstanceId = "other", Member = new Member(sender) { Role = MemberRole.Admin } }).StartsWith("[消息 m7] [群管理员] "), "Master matching must be scoped by adapter instance.");
    Check(!Format(groupMessage with { Platform = "discord", InstanceId = "other" }).Contains("[群主]"), "Other platforms must not use QQ role tags.");
    Check(!Format(groupMessage with { InstanceId = null }).Contains("[Master]"), "Missing adapter identity must not grant Master.");
    Check(AiChatPlugin.DisplayUserId("12345678901234567890") == "123456789012345", "Long displayed user IDs must be capped at 15 characters.");
    var longId = "abcdefghijklmnopqr";
    masterConfig.OwnerPrompt.MasterIds = ["discord-main/" + longId];
    var longMessage = groupMessage with { Platform = "discord", InstanceId = "discord-main", Sender = new User(longId), Member = null };
    Check(Format(longMessage).Contains("[Master]") && !Format(longMessage).Contains(longId), "Master must compare full IDs while only displaying the shortened ID.");
    Check(!Format(longMessage with { InstanceId = "other" }).Contains("[Master]"), "Configured scoped Master must not match another instance.");
    Check(!Format(longMessage with { Sender = new User("abcdefghijklmnoOTHER") }).Contains("[Master]"), "Matching displayed prefixes must not grant Master.");
    masterConfig.OwnerPrompt.MasterIds = [longId];
    Check(Format(longMessage).Contains("[Master]"), "A plain configured Master ID must match exactly.");
    var recorded = new ShiroBot.AiChatPlugin.Proactive.ProactiveTrigger();
    recorded.Record("g", "Alice(123)", "hello", 5, groupMessage.Timestamp, "m7", "[Master] [群主] ");
    Check(recorded.Recent("g", 5) == line, "Memory fallback must preserve the same identity and groupMessage ID format.");

    var first = new ChatTurn("user", [new TextPart(GroupContext.Header + "[10:00] Alice: hello\n[10:01] Bob: yes")], 1) { MessageId = "m1" };
    Check(GroupContext.NewLines("[10:01] Bob: yes\n[10:02] Alice: next\n[10:02] Alice: next", [first]) == "[10:02] Alice: next", "Overlapping context must be deduplicated.");
    var restored = PluginJson.Deserialize<ChatTurn>(PluginJson.Serialize(first))!;
    Check(restored.MessageId == "m1" && GroupContext.NewLines("[10:00] Alice: hello", [restored]) == "", "Deduplication must survive persistence.");
    Check(GroupContext.NewLines("[10:03] Bob: yes", [first]) == "[10:03] Bob: yes", "Repeated text at a new time must remain distinct.");
    Console.WriteLine("PASS: overlapping context, duplicate lines, persisted context and distinct repeated messages");
    return;
}

if (args.Contains("--skills-concurrency-offline")) { await SkillsConcurrencyChecks.RunAsync(); await SkillEnvChecks.RunAsync(); return; }

if (args.Contains("--image-api-offline")) { await ImageApiOfflineChecks.RunAsync(); return; }

if (args.Contains("--nudge-reply-offline")) { await NudgeReplyChecks.RunAsync(); return; }

if (args.Contains("--fallback-keys-offline")) { await MultipleFallbackChecks.RunAsync(); await TavilyKeyChecks.RunAsync(); return; }

if (args is ["--published-config-offline", var publishedDll]) { ConfigSurfaceChecks.PublishedConfigLoadsWithHostSerializer(publishedDll); return; }

ConfigSurfaceChecks.Run();
if (args.Contains("--config-offline")) return;

// Verify the same initialization/application contract used by Dashboard and the host watcher.
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-config-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var configPath = Path.Combine(root, "config.toml");
    File.WriteAllText(configPath, "# existing user configuration");
    var current = new PluginConfig();
    var configContext = DispatchProxy.Create<IConfigContext, TestProxy>();
    ((TestProxy)(object)configContext).Call = (method, _) => method.Name switch
    {
        "get_ConfigPath" => configPath,
        "Load" => current,
        _ => throw new Exception("Unexpected config operation: " + method.Name)
    };
    var bot = DispatchProxy.Create<IBotContext, TestProxy>();
    ((TestProxy)(object)bot).Call = (method, _) => method.Name == "get_Config"
        ? configContext : throw new NotSupportedException();
    var configured = new AiChatPlugin();
    typeof(PluginBase).GetProperty("Context", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(configured, bot);
    var component = (IConfigurableComponent)configured;
    Check(ReferenceEquals(await component.InitializeConfigAsync(configContext), current),
        "Host initialization must expose the loaded config.");
    Invoke(configured, "ApplyConfigDerivatives", true);
    var conversations = typeof(AiChatPlugin).GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(configured);
    var changed = new PluginConfig();
    changed.Default.DefaultPrompt = "updated from Dashboard";
    changed.Behaviour.ReplyWithMention = true;
    await component.ApplyConfigAsync(changed);
    Check(ReferenceEquals(component.CurrentConfig, changed) &&
        ((PluginConfig)component.CurrentConfig!).Behaviour.ReplyWithMention,
        "Host application must update the runtime configuration.");
    Check(ReferenceEquals(conversations, typeof(AiChatPlugin)
        .GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(configured)),
        "Config application must preserve conversation state.");
    try
    {
        await component.ApplyConfigAsync(new PluginConfig(), new CancellationToken(true));
        throw new Exception("Cancelled config application unexpectedly succeeded.");
    }
    catch (OperationCanceledException) { }
    Check(ReferenceEquals(component.CurrentConfig, changed), "Cancelled application must preserve config.");
    await configured.OnUnload();
    Directory.Delete(root, true);
    Console.WriteLine("PASS: host-managed config initialization, live application, conversation preservation and cancellation");
}

if (args.Contains("--live-blog-fetch"))
{
    using var fetch = new HttpFetchTool(new HttpFetchSection { MaxTextChars = 40000, SummarizeLongText = false });
    using var home = JsonDocument.Parse(await fetch.ExecuteAsync("{\"url\":\"https://blog.greepar.uk/\"}"));
    var link = home.RootElement.GetProperty("links").EnumerateArray().Single(l => l.GetProperty("text").GetString() == "友情链接");
    var target = link.GetProperty("url").GetString()!;
    Check(target == "https://blog.greepar.uk/friendlink/", "Homepage must provide the actual friend-link URL.");
    using var friends = JsonDocument.Parse(await fetch.ExecuteAsync(JsonSerializer.Serialize(new { url = target })));
    Check(friends.RootElement.GetProperty("text").GetString()!.Contains("PVPGOOD") &&
        friends.RootElement.GetProperty("links").EnumerateArray().Any(l => l.GetProperty("url").GetString() == "https://2x.nz/"),
        "Following the extracted link must return friend names and URLs.");
    Console.WriteLine("PASS: live blog homepage -> extracted friendlink URL -> friend names and site links.");
    return;
}

if (args.Contains("--live-qq-fetch"))
{
    using var fetch = new HttpFetchTool(new HttpFetchSection { MaxTextChars = 40000, SummarizeLongText = false });
    using var result = JsonDocument.Parse(await fetch.ExecuteAsync("{\"url\":\"https://bot.q.qq.com/wiki/develop/api-v2/openapi/emoji/model.html\"}"));
    var text = result.RootElement.GetProperty("text").GetString()!;
    Check(text.Contains("doge") && text.Contains("表情"), "Live official QQ page must return emoji table text via secure fetch.");
    Console.WriteLine($"PASS: live QQ emoji page through secure fetch with Fake-IP DNS; extracted {text.Length} characters, including emoji table.");
    return;
}

var options = new TomlSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
var template = (string)typeof(AiChatPlugin).GetField("DefaultConfigTemplate", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
var config = TomlSerializer.Deserialize<PluginConfig>(template, options)!;
Check(config.ToolUse.Tavily is { ApiKey.Length: 0 } && config.History.CompactPrompt == HistorySection.DefaultCompactPrompt,
    "Default template must deserialize nested tool config and compact prompt.");
Check(!config.Behaviour.ReplyToNudge && !new PluginConfig().Behaviour.ReplyToNudge &&
    TomlSerializer.Deserialize<PluginConfig>("[behaviour]\nreply_to_nudge = true", options)!.Behaviour.ReplyToNudge,
    "QQ nudge replies must default to off and be configurable through behaviour.reply_to_nudge.");
Check(config.ToolUse.ImageGen.PromptInstructions == "" &&
    TomlSerializer.Deserialize<PluginConfig>("[tool_use.image_gen]\nprompt_instructions = '用中文自然语言描述主体、构图和光影'", options)!
        .ToolUse.ImageGen.PromptInstructions == "用中文自然语言描述主体、构图和光影",
    "Image prompt instructions must default to empty and deserialize from their own tool configuration.");
Check(typeof(PluginConfig).GetProperty("Tavily") is null, "Root config must not expose the removed legacy Tavily section.");
var toolsConfig = new PluginConfig();
toolsConfig.ToolUse.HttpFetch.Enabled = false;
toolsConfig.ToolUse.Tavily.ApiKey = ["test"];
using (var registry = ChatToolRegistry.Create(toolsConfig)) Check(registry.HasTools, "Nested Tavily must register.");
toolsConfig.ToolUse.Tavily.ApiKey = [];
using (var registry = ChatToolRegistry.Create(toolsConfig)) Check(!registry.HasTools, "Tavily without an API key must not register.");
toolsConfig.ToolUse.Enabled = false;
toolsConfig.ToolUse.Tavily.ApiKey = ["test"];
using (var registry = ChatToolRegistry.Create(toolsConfig)) Check(!registry.HasTools && registry.SystemPrompt == "", "Disabled tools must not advertise capabilities.");
Console.WriteLine("PASS: TOML template, nested Tavily config, removed legacy entry and tool disable");

// 模板字段与默认值一致。最大输出 Token 为 0 时不发送该参数。
Check(config.Default.MaxOutputTokens == 0 && config.Default.OutputTokenLimit() is null && new DefaultSection { MaxOutputTokens = 4096 }.OutputTokenLimit() == 4096,
    "Zero max output tokens must mean no limit.");
var legacyConfig = TomlSerializer.Deserialize<PluginConfig>(
    "[default]\nretry_on_timeout_delay_ms = 5\n[owner_prompt]\nenabled = false\n[history]\nmax_turns = 4\npersist = false\n" +
    "[resources]\ncache_dir = 'x'\ndownload_timeout_seconds = 1\n[behaviour]\nfold_above_chars = 0\nanswer_fold_above_chars = 9\n" +
    "warn_on_no_vision = false\nhint_on_empty_input = false\n[tool_use.tavily]\nenabled = false\n" +
    "[proactive]\ninclude_bot_name = false\ninterject = false\njudge_context_messages = 1\nquiet_min_seconds = 0\nquiet_max_seconds = 0", options)!;
Check(legacyConfig.Default.RetryOnTimeoutDelayMs == 1000 && legacyConfig.History.MaxTurns == 0 && legacyConfig.Resources.CacheDir == "data/resource_cache" &&
    legacyConfig.Behaviour.FoldAboveChars == 0 && legacyConfig.Proactive is { JudgeContextMessages: 6, QuietMinSeconds: 3, QuietMaxSeconds: 10, Interjects: true },
    "Configs with removed keys must still load; removed keys must not reach the internal defaults.");
foreach (var removed in new[] { "retry_on_timeout_delay_ms", "max_turns", "persist", "cache_dir", "download_timeout_seconds", "answer_fold_above_chars",
             "warn_on_no_vision", "hint_on_empty_input", "include_bot_name", "interject", "judge_context_messages", "quiet_min_seconds", "quiet_max_seconds" })
    Check(!template.Contains("\n" + removed + " =") && !System.Text.RegularExpressions.Regex.IsMatch(template, @"^\s*" + removed + @"\s*=", System.Text.RegularExpressions.RegexOptions.Multiline),
        $"The template must not expose the removed key {removed}.");
Check(!System.Text.RegularExpressions.Regex.IsMatch(template, @"\[owner_prompt\]\s*\n(\s*#.*\n)*\s*enabled") &&
    !System.Text.RegularExpressions.Regex.IsMatch(template, @"\[tool_use\.tavily\]\s*\n(\s*#.*\n)*\s*enabled") && config.Behaviour.FoldAboveChars == 400,
    "Owner prompt and Tavily are enabled by their text, and folding has a single 400-character default.");
Check(TomlSerializer.Deserialize<PluginConfig>("[history]\nmax_tokens = 64000\ncompact_keep_tokens = 16000\ncompact_keep_turns = 32\ncompact_chunk_tokens = 24000", options)!
        .History.MaxTokens == 64000, "Configs that still contain removed compaction keys must load.");
Check(config.History is { MaxTurns: 0, MaxTokens: 180000, IdleCompactMinutes: 60, IdleCompactTokens: 80000, IdleCompactKeepTokens: 24000,
        ArchiveCompacted: true, ArchiveRetentionDays: 90 } &&
    config.Resources.RecursiveDepth == 3 && config.Resources.MaxFileExcerptChars == 16000
    && config.Default.SharedPromptSuffix == DefaultSection.DefaultSharedPromptSuffix, "Template defaults must match the config class.");
Check(!config.History.CompactPrompt.Contains("长期记忆") && DefaultSection.DefaultSharedPromptSuffix.Contains("完整回答"),
    "History compaction must be called a history summary and group replies may answer in full.");
{
    var limits = new AiChatPlugin();
    var limitConfig = new PluginConfig();
    limitConfig.History.MaxTurns = 0;
    limitConfig.History.MaxTokens = 100_000;
    Set(limits, "_config", limitConfig);
    var many = new ConversationState(new ConversationKey("i", ChatScene.Group, "g", "u"));
    for (var i = 0; i < 200; i++) many.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart("嗯")], i));
    Check(!(bool)Invoke(limits, "NeedsCompaction", many), "Short unlimited histories must not compact before token or safety pressure.");
    limitConfig.History.MaxTokens = 2_560_000;
    while (many.Turns.Count < 1599) many.Turns.Add(new ChatTurn(many.Turns.Count % 2 == 0 ? "user" : "assistant", [new TextPart("嗯")], many.Turns.Count));
    Check(!(bool)Invoke(limits, "NeedsCompaction", many), "Safety compaction must not trigger below 80 percent of the cap.");
    many.Turns.Add(new ChatTurn("assistant", [new TextPart("嗯")], 1599));
    Check((bool)Invoke(limits, "NeedsCompaction", many), "Unlimited histories must compact before the storage safety cap even with a very large token budget.");
    limitConfig.History.MaxTurns = 20;
    Check((bool)Invoke(limits, "NeedsCompaction", many), "A turn limit must still trigger compaction.");
    // 旧版本默认提示词升级成当前默认值，自定义内容保持不变。
    limitConfig.History.CompactPrompt = HistorySection.LongTermMemoryCompactPrompt;
    limitConfig.Default.SharedPromptSuffix = DefaultSection.ShortOnlySharedPromptSuffix;
    AiChatPlugin.UpgradeLegacyDefaults(limitConfig);
    Check(limitConfig.History.CompactPrompt == HistorySection.DefaultCompactPrompt && limitConfig.Default.SharedPromptSuffix == DefaultSection.DefaultSharedPromptSuffix,
        "Previous default prompts must upgrade to the current defaults.");
}
Console.WriteLine("PASS: unlimited output tokens and history turns, template defaults and prompt upgrades");

var plugin = new AiChatPlugin();
var primary = Model("primary");
var backup = Model("backup");
config = new PluginConfig { Models = [primary, backup] };
config.Default.FallbackModel = "backup";
config.Default.RetryOnTimeoutMaxAttempts = 2;
config.Default.RetryOnTimeoutDelayMs = 100;
Set(plugin, "_config", config);
var handler = new StubHandler(body => body.GetProperty("model").GetString() == "primary"
    ? Completion("") : Completion("fallback answer"));
using (var client = Client(handler))
{
    Func<ModelEntry, Task<string>> operation = model => client.ChatAsync(config.Default, model,
        new OpenAiChatRequest { Model = model.Name, Messages = [new OpenAiMessage { Content = "question" }] });
    var answer = await (Task<string>)Invoke(plugin, "ExecuteTextWithFallbackAsync", primary, operation, CancellationToken.None, false);
    Check(answer == "fallback answer" && handler.Requests.Select(r => r.GetProperty("model").GetString())
        .SequenceEqual(["primary", "primary", "backup"]), "Fallback must run after primary retries.");
}
config.Default.FallbackModel = "primary";
var attempts = 0;
try
{
    Func<ModelEntry, Task<string>> fail = _ => { attempts++; throw new InvalidOperationException("failure"); };
    await (Task<string>)Invoke(plugin, "ExecuteTextWithFallbackAsync", primary, fail, CancellationToken.None, false);
    throw new Exception("Expected failure for identical fallback.");
}
catch (InvalidOperationException) { Check(attempts == 1, "Same fallback must not retry itself."); }
config.Default.FallbackModel = "missing";
attempts = 0;
try
{
    Func<ModelEntry, Task<string>> fail = _ => { attempts++; throw new InvalidOperationException("failure"); };
    await (Task<string>)Invoke(plugin, "ExecuteTextWithFallbackAsync", primary, fail, CancellationToken.None, false);
    throw new Exception("Expected failure for unregistered fallback.");
}
catch (InvalidOperationException) { Check(attempts == 1, "Missing fallback must preserve primary error."); }
Console.WriteLine("PASS: empty-response retries then fallback, identical and missing fallback guards");

handler = new StubHandler(_ => """
    {"choices":[{"message":{"role":"assistant","content":"","reasoning_content":"private reasoning payload","tool_calls":[
    {"id":"a","type":"function","function":{"name":"first","arguments":"{}"}},
    {"id":"b","type":"function","function":{"name":"second","arguments":"{}"}},
    {"id":"c","type":"function","function":{"name":"first","arguments":"{}"}},
    {"id":"d","type":"function","function":{"name":"unknown","arguments":"{}"}}
    ]}}]}
    """);
using (var client = Client(handler))
using (var registry = new ChatToolRegistry())
{
    var toolLog = new ToolLogChecks.CaptureLogger();
    using var logScope = BotLog.BeginScope(toolLog);
    var first = new FakeTool("first");
    var second = new FakeTool("second");
    registry.Register(first);
    registry.Register(second);
    handler.Respond = body => handler.Requests.Count == 1 ? handler.RespondInitial : Completion("tool answer");
    var answer = await registry.ChatAsync(client, primary, [new OpenAiMessage { Content = "question" }], 1);
    Check(answer == "tool answer" && first.Calls == 2 && second.Calls == 1, "All calls in the permitted round must execute under the shared round limit.");
    var definitions = handler.Requests[0].GetProperty("tools");
    Check(definitions.GetArrayLength() == 2 && handler.Requests[1].GetProperty("tools").GetRawText() == definitions.GetRawText() &&
        handler.Requests[1].GetProperty("tool_choice").GetString() == "none", "Final round must disable calls while preserving tool definitions.");
    var assistantWithTools = handler.Requests[1].GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "assistant");
    Check(assistantWithTools.GetProperty("reasoning_content").GetString() == "private reasoning payload" && !answer.Contains("private reasoning payload"),
        "JSON tool response reasoning must pass back unchanged without entering visible reply.");
    var results = handler.Requests[1].GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == "tool").ToArray();
    Check(results.Length == 4 && results[2].GetProperty("content").GetString() == "first result" && results[3].GetProperty("content").GetString()!.Contains("Unknown"), "Repeated calls in the same round must execute, and unknown calls still need matching tool replies.");
    Check(toolLog.Lines.Count(l => l.Contains("ToolUse 开始")) == 3 && toolLog.Lines.Count(l => l.Contains("ToolUse 完成")) == 3 &&
        toolLog.Lines.Count(l => l.Contains("ToolUse 拒绝")) == 1, "Every executed and rejected tool call must be logged independently.");

    handler.Requests.Clear();
    handler.Status = _ => handler.Requests.Count == 2 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
    handler.Respond = _ => handler.Requests.Count switch
    {
        1 => handler.RespondInitial,
        2 => """{"error":{"message":"Unsupported parameter: tool_choice"}}""",
        _ => Completion("compatible answer")
    };
    answer = await registry.ChatAsync(client, primary, [new OpenAiMessage { Content = "question" }], 1);
    Check(answer == "compatible answer" && first.Calls == 4 && second.Calls == 2 && handler.Requests.Count == 3 &&
        handler.Requests[1].GetProperty("messages").GetRawText() == handler.Requests[2].GetProperty("messages").GetRawText() &&
        !handler.Requests[2].TryGetProperty("tools", out _) && !handler.Requests[2].TryGetProperty("tool_choice", out _),
        "An endpoint rejecting tool_choice must receive the same transcript without tools and without rerunning tools.");
}
using (var tool = new TavilySearchTool(new TavilySection(), ""))
    Check((await tool.ExecuteAsync("{\"query\":42}")).Contains("invalid"), "Non-string query must return a validation error.");
Console.WriteLine("PASS: shared tool round limit, repeated calls, unknown tools, final answer and argument validation");

// 回复声称已执行操作却没调用工具时，纠正一次让模型真正调用；执行过的工具整理成程序记录写进历史。
{
    Check(ToolCallRecord.CheckClaims("好，整张画面纯 #ffff00 正黄色已经提交生图排队啦，画好会单独发出来~", new HashSet<string> { "imagegen" }, new HashSet<string>()) is { } fix &&
        fix.Contains("imagegen"), "An image claim without an imagegen call must ask for a correction.");
    Check(ToolCallRecord.CheckClaims("已经提交生图排队啦", new HashSet<string> { "imagegen" }, new HashSet<string> { "imagegen" }) is null &&
        ToolCallRecord.CheckClaims("已经提交生图排队啦", new HashSet<string>(), new HashSet<string>()) is null &&
        ToolCallRecord.CheckClaims("哈哈这图画得真好看", new HashSet<string> { "imagegen" }, new HashSet<string>()) is null &&
        ToolCallRecord.CheckClaims("你好呀，今天想聊点什么？", new HashSet<string> { "imagegen", "timer_tool", "memory_note" }, new HashSet<string>()) is null,
        "Claims must only be checked for available tools that were not called, and ordinary chat must pass.");
    Check(ToolCallRecord.CheckClaims("好的，明天早上八点的提醒已经设好了", new HashSet<string> { "timer_tool" }, new HashSet<string>()) is not null &&
        ToolCallRecord.CheckClaims("已经记进记忆本了", new HashSet<string> { "memory_note" }, new HashSet<string>()) is not null,
        "Timer and memory claims without calls must also be corrected.");

    var claimHandler = new StubHandler(_ => "");
    claimHandler.Respond = _ => claimHandler.Requests.Count switch
    {
        1 => Completion("好，已经提交生图排队啦，画好会单独发出来~"),
        2 => """{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"g1","type":"function","function":{"name":"imagegen","arguments":"{\"prompt\":\"solid #ffff00 yellow\"}"}}]}}]}""",
        _ => Completion("这次真的提交啦，画好单独发你~")
    };
    var imageFake = new FakeTool("imagegen");
    using (var claimClient = Client(claimHandler))
    using (var claimRegistry = new ChatToolRegistry())
    {
        claimRegistry.Register(imageFake);
        var transcript = new List<OpenAiMessage> { new() { Role = "user", Content = "生成一张图片，填满#ffff00" } };
        var start = transcript.Count;
        var reply = await claimRegistry.ChatAsync(claimClient, primary, transcript, 3,
            verifyFinal: (text, called) => ToolCallRecord.CheckClaims(text, new HashSet<string> { "imagegen" }, called));
        Check(reply == "这次真的提交啦，画好单独发你~" && imageFake.Calls == 1 && claimHandler.Requests.Count == 3,
            "A false claim must be corrected once so the model actually calls the tool.");
        Check(claimHandler.Requests[1].GetProperty("messages").EnumerateArray()
                .Any(m => m.GetProperty("role").GetString() == "system" && m.GetProperty("content").GetString()!.Contains("没有调用 imagegen")),
            "The retry must explain that the claimed action was not executed.");
        var record = ToolCallRecord.Describe(transcript.Skip(start).ToList());
        Check(record.StartsWith(ToolCallRecord.Prefix) && record.Contains("imagegen（solid #ffff00 yellow）→ imagegen result"),
            "The executed tool call must be summarized as a program record.");
        Check(ToolCallRecord.Describe([new OpenAiMessage { Role = "assistant", Content = "hi" }]) == "",
            "Turns without tool calls must not get a record.");

        // 只读工具的结果在历史里多保留一些，追问时模型还能看到读到的内容；总量受预算限制。
        var page = new string('页', 1000);
        List<OpenAiMessage> readTranscript = [new OpenAiMessage { Role = "assistant", Content = "", ToolCalls =
            Enumerable.Range(0, 6).Select(i => new OpenAiToolCall { Id = $"r{i}", Type = "function",
                Function = new OpenAiToolCallFunction { Name = i < 5 ? "http_fetch" : "imagegen", Arguments = $$"""{"url":"https://e.com/{{i}}"}""" } }).ToList() }];
        readTranscript.AddRange(Enumerable.Range(0, 6).Select(i => new OpenAiMessage { Role = "tool", ToolCallId = $"r{i}", Content = page }));
        var readRecord = ToolCallRecord.Describe(readTranscript, new HashSet<string> { "http_fetch" });
        // 记录前缀本身也含“；”，只看工具结果部分。
        var kept = readRecord[ToolCallRecord.Prefix.Length..].Split('；').Select(part => part.Count(c => c == '页')).ToList();
        Check(kept.Count == 6 && kept.Take(4).All(n => n == ToolCallRecord.ReadOnlyResultChars)
              && kept[4] == 80 && kept[5] == 80,
            $"Read-only results must keep {ToolCallRecord.ReadOnlyResultChars} chars within the budget; other tools stay clipped. Got {string.Join(",", kept)}.");
        Check(ToolCallRecord.Describe(readTranscript)[ToolCallRecord.Prefix.Length..].Split('；').All(part => part.Count(c => c == '页') == 80),
            "Without read-only names every result keeps the short clip.");
    }

    // 长任务上下文：批量清理较早的大工具结果、长任务放宽轮数、过长时压缩进度。
    {
        static OpenAiMessage ToolResult(string id, int chars) => new() { Role = "tool", ToolCallId = id, Content = $"快照{id} " + new string('页', chars) };
        static OpenAiMessage Call(string id) => new() { Role = "assistant", Content = "", ToolCalls = [new OpenAiToolCall { Id = id, Function = new OpenAiToolCallFunction { Name = "browser_snapshot", Arguments = "{}" } }] };
        var contextOptions = new ToolContextOptions(KeepRecentResults: 3, ClearAfterTokens: 60_000, ClearAtLeastTokens: 20_000, CompactAfterTokens: 0);
        var loop = new List<OpenAiMessage> { new() { Role = "system", Content = "人设" }, new() { Role = "user", Content = "去网站上操作" } };
        for (var i = 0; i < 5; i++) { loop.Add(Call($"c{i}")); loop.Add(ToolResult($"c{i}", 10_000)); }
        var untouched = loop.Select(m => (string)m.Content).ToList();
        Check(ToolContextManager.ClearOldResults(loop, 2, contextOptions) == 0 && loop.Select(m => (string)m.Content).SequenceEqual(untouched),
            "Below the threshold nothing may be cleared.");
        loop.Add(Call("c5")); loop.Add(ToolResult("c5", 10_000));
        var saved = ToolContextManager.ClearOldResults(loop, 2, contextOptions);
        var results = loop.Where(m => m.Role == "tool").Select(m => (string)m.Content).ToList();
        Check(saved >= 20_000 && results.Take(3).All(r => r.StartsWith(ToolContextManager.ClearedPrefix) && r.Contains("browser_snapshot") && r.Contains("快照c"))
              && results.Skip(3).All(r => r.Length > 10_000) && (string)loop[1].Content == "去网站上操作",
            "At the threshold older large results are cleared in one batch; the latest ones, the prefix and the user message stay.");
        loop.Add(Call("c6")); loop.Add(ToolResult("c6", 10_000));
        Check(ToolContextManager.ClearOldResults(loop, 2, contextOptions) == 0, "Right after a batch the next result must not trigger another clear.");
        var smallGain = new List<OpenAiMessage> { new() { Role = "user", Content = "x" } };
        for (var i = 0; i < 4; i++) { smallGain.Add(Call($"s{i}")); smallGain.Add(ToolResult($"s{i}", i == 0 ? 1_500 : 30_000)); }
        Check(ToolContextManager.ClearOldResults(smallGain, 1, contextOptions) == 0, "Clearing that saves less than the minimum must be skipped.");

        // 模拟 10 步浏览器任务：前缀只在批量清理时改写，其余轮次逐字节延续；最大请求有上限。
        var steps = 0;
        var browserHandler = new StubHandler(request =>
        {
            if (!request.TryGetProperty("messages", out var messages)) return Completion("init");
            var toolCount = messages.EnumerateArray().Count(m => m.GetProperty("role").GetString() == "tool");
            if (toolCount >= 10) return Completion("操作完成");
            return $$$"""{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"b{{{toolCount}}}","type":"function","function":{"name":"browser","arguments":"{}"}}]}}]}""";
        });
        var browser = new BigTool("browser", 15_000, () => Interlocked.Increment(ref steps));
        using (var browserClient = Client(browserHandler))
        using (var browserRegistry = new ChatToolRegistry { ContextOptions = contextOptions })
        {
            browserRegistry.Register(browser);
            var transcript = new List<OpenAiMessage> { new() { Role = "system", Content = "人设" }, new() { Role = "user", Content = "去网站上操作" } };
            var answer = await browserRegistry.ChatAsync(browserClient, primary, transcript, 20);
            var requests = browserHandler.Requests.Where(r => r.TryGetProperty("messages", out _)).ToList();
            List<string> Messages(JsonElement r) => r.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
            var rewrites = 0;
            for (var i = 1; i < requests.Count; i++)
            {
                var previous = Messages(requests[i - 1]);
                if (!Messages(requests[i]).Take(previous.Count).SequenceEqual(previous)) rewrites++;
            }
            var largest = requests.Max(r => r.GetRawText().Length);
            Check(answer == "操作完成" && steps == 10, $"The browser task must finish all steps. Got '{answer}', steps={steps}.");
            Console.WriteLine($"  browser sim (10 steps × 15k chars): requests={requests.Count}, prefix rewrites={rewrites}, largest={largest / 1000}k bytes, total sent={requests.Sum(r => (long)r.GetRawText().Length) / 1000}k bytes");
            Check(rewrites is >= 1 and <= 3, $"The prefix may only be rewritten at batch clears, got {rewrites} rewrites in {requests.Count} requests.");
            Check(largest < 6 * 15_000 * 7, $"Requests must stay bounded by clearing; largest was {largest} bytes.");
        }

        // 发过进度消息后放宽轮数：普通上限 3 轮，长任务上限 12 轮，模型做 6 步也能做完。
        StubHandler LongHandler() => new(request =>
        {
            if (!request.TryGetProperty("messages", out var messages)) return Completion("init");
            var toolCount = messages.EnumerateArray().Count(m => m.GetProperty("role").GetString() == "tool");
            if (request.TryGetProperty("tool_choice", out var choice) && choice.GetString() == "none") return Completion("被迫收尾");
            if (toolCount == 0 && Text(request).Contains("send_message"))
                return """{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"p","type":"function","function":{"name":"send_message","arguments":"{\"text\":\"在弄了\"}"}}]}}]}""";
            if (toolCount >= 6) return Completion("六步都做完了");
            return $$$"""{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"w{{{toolCount}}}","type":"function","function":{"name":"work","arguments":"{}"}}]}}]}""";
        });
        static string Text(JsonElement element) => JsonSerializer.Serialize(element, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var progress = new List<string>();
        foreach (var withProgress in new[] { true, false })
        {
            var handler2 = LongHandler();
            using var client2 = Client(handler2);
            using var registry2 = new ChatToolRegistry { ContextOptions = new ToolContextOptions(LongTaskMaxRounds: 12) };
            registry2.Register(new BigTool("work", 10, () => 0));
            if (withProgress) registry2.Register(new SendMessageTool((text, _) => { progress.Add(text); return Task.CompletedTask; }));
            var answer2 = await registry2.ChatAsync(client2, primary, [new OpenAiMessage { Role = "user", Content = "做个长任务" }], 3);
            Check(withProgress ? answer2 == "六步都做完了" && progress.SequenceEqual(["在弄了"]) : answer2 == "被迫收尾",
                $"Long-task rounds apply only after a progress message (progress={withProgress}, got '{answer2}').");
        }

        // 清理后仍然太长：压缩成进度摘要，后续请求不再带旧的工具结果。
        var compactHandler = new StubHandler(request =>
        {
            if (!request.TryGetProperty("messages", out var messages)) return Completion("init");
            if (Text(request).Contains("整理进度")) return Completion("进度摘要：已登录，停在设置页");
            var toolCount = messages.EnumerateArray().Count(m => m.GetProperty("role").GetString() == "tool");
            if (Text(request).Contains("进度摘要：已登录") && toolCount >= 1) return Completion("全部完成");
            return $$$"""{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"k{{{toolCount}}}","type":"function","function":{"name":"browser","arguments":"{}"}}]}}]}""";
        });
        using (var compactClient = Client(compactHandler))
        using (var compactRegistry = new ChatToolRegistry { ContextOptions = new ToolContextOptions(ClearAfterTokens: 1_000_000, CompactAfterTokens: 40_000) })
        {
            compactRegistry.Register(new BigTool("browser", 15_000, () => 0));
            var compacted = new List<OpenAiMessage> { new() { Role = "system", Content = "人设" }, new() { Role = "user", Content = "去网站上操作" } };
            var answer3 = await compactRegistry.ChatAsync(compactClient, primary, compacted, 20);
            var afterCompaction = compactHandler.Requests.Where(r => r.TryGetProperty("messages", out _) && Text(r).Contains("进度摘要：已登录")).ToList();
            Check(answer3 == "全部完成" && afterCompaction.Count >= 1 && Text(afterCompaction[0]).Contains(ToolContextManager.CompactedPrefix)
                  && afterCompaction[0].GetProperty("messages")[1].GetProperty("content").GetString() == "去网站上操作"
                  && afterCompaction[0].GetRawText().Length < 40_000,
                "Over the compaction threshold the steps are summarized; the user message stays and old results are dropped.");
        }
    }
    Console.WriteLine("PASS: long-task context: batched clearing, stable prefix between clears, progress-gated rounds, compaction");

    // 纠正最多一次：模型坚持只说不做时，接受第二次回复，不无限重试。
    var stubborn = new StubHandler(_ => Completion("已经提交生图排队啦"));
    using (var stubbornClient = Client(stubborn))
    using (var stubbornRegistry = new ChatToolRegistry())
    {
        stubbornRegistry.Register(new FakeTool("imagegen"));
        var reply = await stubbornRegistry.ChatAsync(stubbornClient, primary, [new OpenAiMessage { Role = "user", Content = "画图" }], 3,
            verifyFinal: (text, called) => ToolCallRecord.CheckClaims(text, new HashSet<string> { "imagegen" }, called));
        Check(stubborn.Requests.Count == 2 && reply == "已经提交生图排队啦", "Claim correction must happen at most once per reply.");
    }
    Console.WriteLine("PASS: false action claims are corrected once and executed tool calls are recorded for history");
}

var compactor = Model("compactor");
config.Models.Add(compactor);
config.History.CompactModel = "compactor";
config.Default.FallbackModel = "backup";
handler = new StubHandler(_ => Completion("custom summary"));
handler.Status = _ => handler.Requests.Count < 4 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
using (var client = Client(handler))
{
    config.History.MaxTurns = 4;
    config.History.CompactPrompt = "custom compact prompt";
    Set(plugin, "_openAi", client);
    Set(plugin, "_conversations", new ConversationStore(Path.GetTempPath(), false));
    var state = new ConversationState(new ConversationKey("test-instance", ChatScene.Friend, "1", "1"));
    for (var i = 0; i < 8; i++) state.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart($"turn {i}")], i));
    state.Turns.Insert(2, new ChatTurn("assistant", [new TextPart("old image")], 1));
    state.Turns.Add(new ChatTurn("assistant", [new TextPart("latest image")], 8));
    state.Summary = "old memory";
    await (Task)Invoke(plugin, "TryCompactConversationAsync", state, primary, CancellationToken.None);
    var compactMessages = handler.Requests[0].GetProperty("messages");
    Check(handler.Requests.Select(r => r.GetProperty("model").GetString()).SequenceEqual(["compactor", "compactor", "backup", "backup"]) &&
        handler.Requests.All(r => r.GetProperty("messages").GetRawText() == compactMessages.GetRawText()),
        "HTTP 503 compaction failures must retry the configured compactor and fallback using the same transcript.");
    Check(compactMessages[0].GetProperty("content").GetString() == "custom compact prompt", "Compact must send configured system prompt.");
    var compactInput = compactMessages[1].GetProperty("content").GetString()!;
    Check(compactMessages.GetArrayLength() == 2 && compactInput.Contains("old memory") && compactInput.Contains("用户: turn 0") &&
        compactInput.Contains("机器人: old image") && compactInput.Contains("机器人: turn 5") &&
        !compactInput.Contains("turn 6") && !compactInput.Contains("latest image"),
        "Compact must merge only the older transcript with the previous summary, even with an odd message count.");
    Check(state.Summary == "custom summary" && state.Turns.Select(t => t.Role).SequenceEqual(["user", "assistant", "assistant"]) &&
        state.Turns[0].Parts.OfType<TextPart>().Single().Text == "turn 6" &&
        state.Turns[^1].Parts.OfType<TextPart>().Single().Text == "latest image",
        "Compact must keep the latest user turn, its reply and its additional image notice together.");

    // 只有 2 轮但 token 超过预算的 75% 时也要压缩，且至少保留最近一对。
    config.History.MaxTokens = 1000;
    var big = new ConversationState(new ConversationKey("test-instance", ChatScene.Friend, "1", "2"));
    for (var i = 0; i < 4; i++) big.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart(new string('字', 300))], i));
    await (Task)Invoke(plugin, "TryCompactConversationAsync", big, primary, CancellationToken.None);
    Check(big.Turns.Count == 2 && big.Summary == "custom summary", "Token pressure must compact even below the turn threshold.");

    config.History.MaxTurns = 0;
    config.History.MaxTokens = 256000;
    var longChat = new ConversationState(new ConversationKey("test-instance", ChatScene.Group, "long", "0"));
    for (var i = 0; i < 200; i++)
        longChat.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart(new string('字', 1000))], i));
    var expectedRecent = longChat.Turns.TakeLast(14).ToArray();
    Check(await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", longChat, primary, CancellationToken.None) &&
        longChat.Turns.SequenceEqual(expectedRecent), "A 256K history budget must compact down to at most 16K recent tokens at complete turn boundaries.");
    var compactRequests = handler.Requests.Count;
    for (var i = 0; i < 4; i++)
        longChat.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart(new string('字', 16000))], 200 + i));
    Check(!await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", longChat, primary, CancellationToken.None) &&
        handler.Requests.Count == compactRequests, "Two large rounds after compaction must leave substantial room before the next summary request.");
}
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-memory-" + Guid.NewGuid().ToString("N"));
    var store = new ConversationStore(root, true);
    var key = new ConversationKey("test-instance", ChatScene.Friend, "1", "1");
    var state = await store.AcquireAsync(key);
    state.Summary = "人物：小明";
    state.Turns.Add(new ChatTurn("user", [new TextPart("hi")], 1));
    state.Turns.Add(new ChatTurn("assistant", [new TextPart("hello")], 2));
    await store.RewriteAsync(state);
    await store.AppendTurnsAsync(state, new ChatTurn("user", [new TextPart("again")], 3), new ChatTurn("assistant", [new TextPart("ok")], 4));
    store.Release(key);
    state = await store.AcquireAsync(key);
    Check(state.Summary == "人物：小明" && state.Turns.Count == 4 && state.Turns.All(t => t.Role != "summary"),
        "Long-term memory must survive reload separately from turns.");
    state.SharedPrompt = "shared prompt";
    store.SaveMetadata(state);
    var clearedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
    store.Clear(key, clearedAt);
    store.Release(key);
    state = await store.AcquireAsync(key);
    Check(state.Summary is null && state.Turns.Count == 0, "Clearing a conversation must also clear its long-term memory.");
    Check(state.ClearedAt == clearedAt.ToUnixTimeMilliseconds() && state.SharedPrompt == "shared prompt" && store.GetClearedAt(key) == clearedAt,
        "Clearing must record the clear time and keep shared settings.");
    // AI 请求占着会话锁时，#model/#prompt 读写 metadata 不能被阻塞；旧状态保存时不能覆盖期间的 #clear。
    var stale = store.LoadMetadata(key);
    var laterClear = clearedAt.AddMinutes(5);
    var metadataTask = Task.Run(() =>
    {
        store.Clear(key, laterClear);
        stale.SharedModel = "sg-model";
        store.SaveMetadata(stale);
        return store.LoadMetadata(key);
    });
    Check(metadataTask.Wait(TimeSpan.FromSeconds(5)), "Metadata access must not wait for the conversation lock.");
    Check(metadataTask.Result is { SharedModel: "sg-model", SharedPrompt: "shared prompt" } meta &&
        meta.ClearedAt == laterClear.ToUnixTimeMilliseconds(),
        "Saving shared settings from an older state must keep a newer clear time.");
    store.Release(key);

    var legacyKey = new ConversationKey("test-instance", ChatScene.Friend, "1", "3");
    var legacy = await store.AcquireAsync(legacyKey);
    legacy.Turns.Add(new ChatTurn("assistant", [new TextPart("[对话摘要] 旧摘要")], 1));
    legacy.Turns.Add(new ChatTurn("user", [new TextPart("hi")], 2));
    await store.RewriteAsync(legacy);
    store.Release(legacyKey);
    legacy = await store.AcquireAsync(legacyKey);
    Check(legacy.Summary == "旧摘要" && legacy.Turns.Single().Role == "user", "Legacy summary turns must migrate into long-term memory.");
    store.Release(legacyKey);
    Directory.Delete(root, true);
}
Console.WriteLine("PASS: compaction fallback and retries, token-triggered compact, persistence, clear and legacy migration");

// Compaction works with oversized legacy histories. Failure preserves the complete transcript.
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-compact-cap-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var capConfig = new PluginConfig();
        capConfig.History.MaxTurns = 0;
        capConfig.History.MaxTokens = 2_560_000;
        capConfig.Default.RetryOnTimeoutDelayMs = 100;
        var capPlugin = new AiChatPlugin();
        Set(capPlugin, "_config", capConfig);
        var capStore = new ConversationStore(root, true);
        Set(capPlugin, "_conversations", capStore);
        var capKey = new ConversationKey("cap", ChatScene.Group, "test", "u");
        var capState = new ConversationState(capKey) { Summary = "existing summary" };
        for (int i = 0; i < 2002; i++) capState.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart("original " + i)], i));
        await capStore.RewriteAsync(capState);
        capState = await capStore.AcquireAsync(capKey);
        Check(capState.Turns.Count == 2002 && capState.Turns[0].Parts.OfType<TextPart>().Single().Text == "original 0",
            "Loading an oversized legacy history must not discard its oldest messages before compaction.");
        var summaryHandler = new StubHandler(_ => Completion("merged summary"));
        using (var capClient = Client(summaryHandler))
        {
            Set(capPlugin, "_openAi", capClient);
            var stateForCompact = capState;
            await capStore.AppendTurnsAsync(capState, new ChatTurn("user", [new TextPart("latest user")], 2002),
                new ChatTurn("assistant", [new TextPart("latest answer")], 2003),
                () => (Task<bool>)Invoke(capPlugin, "TryCompactConversationAsync", stateForCompact, primary, CancellationToken.None));
            var input = summaryHandler.Requests.Single().GetProperty("messages")[1].GetProperty("content").GetString()!;
            Check(input.Contains("original 0") && input.Contains("original 1939") && !input.Contains("original 1940") && !input.Contains("latest user"),
                "Compact must send the entire older transcript and leave the most recent 32 rounds intact.");
            Check(capState.Summary == "merged summary" && capState.Turns.Count == 64 &&
                capState.Turns[^1].Parts.OfType<TextPart>().Single().Text == "latest answer",
                "Turn-triggered compaction must honor the recent-round target and keep the current answer.");
        }
        capStore.Release(capKey);
        var reloaded = await capStore.AcquireAsync(capKey);
        Check(reloaded.Summary == "merged summary" && reloaded.Turns.Count == 64 &&
            reloaded.Turns.Count(t => t.Parts.OfType<TextPart>().Any(p => p.Text == "latest answer")) == 1,
            "A compacted append must persist the summary and latest pair exactly once.");
        capStore.Release(capKey);

        var failedKey = new ConversationKey("cap", ChatScene.Group, "failed", "u");
        var failed = await capStore.AcquireAsync(failedKey);
        failed.Summary = "old summary";
        for (int i = 0; i < 2000; i++) failed.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart("failed " + i)], i));
        await capStore.RewriteAsync(failed);
        var failureHandler = new StubHandler(_ => Completion("unused"))
            { Respond = _ => throw new HttpRequestException("fixture unavailable") };
        using (var failureClient = Client(failureHandler))
        {
            Set(capPlugin, "_openAi", failureClient);
            await capStore.AppendTurnsAsync(failed, new ChatTurn("user", [new TextPart("kept user")], 2000),
                new ChatTurn("assistant", [new TextPart("kept answer")], 2001),
                () => (Task<bool>)Invoke(capPlugin, "TryCompactConversationAsync", failed, primary, CancellationToken.None));
        }
        capStore.Release(failedKey);
        failed = await capStore.AcquireAsync(failedKey);
        Check(failed.Summary == "old summary" && failed.Turns.Count == 2002 &&
            failed.Turns[0].Parts.OfType<TextPart>().Single().Text == "failed 0" &&
            failed.Turns[^1].Parts.OfType<TextPart>().Single().Text == "kept answer",
            "Failed summaries must keep the oldest and newest turns on disk with the previous summary.");
        capStore.Release(failedKey);

        var canceled = new ConversationState(new ConversationKey("cap", ChatScene.Group, "canceled", "u"));
        try
        {
            await capStore.AppendTurnsAsync(canceled, new ChatTurn("user", [new TextPart("delivered user")], 1),
                new ChatTurn("assistant", [new TextPart("delivered answer")], 2),
                () => Task.FromException<bool>(new OperationCanceledException()));
            throw new Exception("Compaction cancellation was swallowed");
        }
        catch (OperationCanceledException) { }
        var persistedCanceled = await capStore.AcquireAsync(canceled.Key);
        Check(persistedCanceled.Turns.Count == 2, "Canceled compaction must still save an already delivered pair.");
        capStore.Release(canceled.Key);

        var failingPath = Path.Combine(root, "data", "conversations", failed.Key.ToFileSafeString() + ".jsonl");
        var originalFile = File.ReadAllBytes(failingPath);
        Directory.CreateDirectory(failingPath + ".tmp");
        var snapshot = failed.Turns.ToArray();
        using (var writingClient = Client(new StubHandler(_ => Completion("must not replace old summary"))))
        {
            Set(capPlugin, "_openAi", writingClient);
            Check(!await (Task<bool>)Invoke(capPlugin, "TryCompactConversationAsync", failed, primary, CancellationToken.None),
                "Write failure must report unsuccessful compaction.");
        }
        Check(failed.Summary == "old summary" && failed.Turns.SequenceEqual(snapshot) && originalFile.AsSpan().SequenceEqual(File.ReadAllBytes(failingPath)),
            "A summary write failure must leave both original history and summary intact.");
    }
    finally { Directory.Delete(root, recursive: true); }
    Console.WriteLine("PASS: full legacy transcripts, persisted pairs, summary failure, cancellation and write failure");
}

// Post-reply compaction runs in the background: chats keep appending meanwhile, the result is written once,
// and a #clear during summarization discards it.
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-compact-bg-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var bgConfig = new PluginConfig();
        bgConfig.History.MaxTurns = 0;
        bgConfig.History.MaxTokens = 2_560_000;
        var bgPlugin = new AiChatPlugin();
        Set(bgPlugin, "_config", bgConfig);
        var bgStore = new ConversationStore(root, true);
        Set(bgPlugin, "_conversations", bgStore);
        var compactions = (System.Collections.Concurrent.ConcurrentDictionary<ConversationKey, Task>)typeof(AiChatPlugin)
            .GetField("_backgroundCompactions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bgPlugin)!;
        async Task Seed(ConversationKey key)
        {
            var seed = new ConversationState(key) { Summary = "old summary" };
            for (int i = 0; i < 1700; i++) seed.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart("bg " + i)], i));
            await bgStore.RewriteAsync(seed, throwOnFailure: true);
        }
        async Task WaitIdle()
        {
            foreach (var task in compactions.Values.ToArray()) await task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(compactions.IsEmpty, "Background compaction must unregister when finished.");
        }

        using var entered = new SemaphoreSlim(0);
        using var gate = new ManualResetEventSlim(false);
        var bgHandler = new StubHandler(_ => Completion("bg summary"));
        bgHandler.Respond = _ => { entered.Release(); gate.Wait(TimeSpan.FromSeconds(10)); return Completion("bg summary"); };
        using var bgClient = Client(bgHandler);
        Set(bgPlugin, "_openAi", bgClient);

        var key = new ConversationKey("bg", ChatScene.Group, "kept", "u");
        await Seed(key);
        var before = await bgStore.AcquireAsync(key);
        var keptBefore = before.Turns.Skip(1636).Select(bgStore.Fingerprint).ToList();
        bgStore.Release(key);
        Invoke(bgPlugin, "ScheduleBackgroundCompaction", key, primary);
        Invoke(bgPlugin, "ScheduleBackgroundCompaction", key, primary);
        Check(await entered.WaitAsync(TimeSpan.FromSeconds(10)), "Background compaction must start summarizing.");
        Check(compactions.Count == 1, "Only one background compaction may run per conversation.");
        var during = await bgStore.AcquireAsync(key).WaitAsync(TimeSpan.FromSeconds(2));
        Check(during.Summary == "old summary" && during.Turns.Count == 1700, "Chats during background compaction must still see the old history.");
        await bgStore.AppendTurnsAsync(during, new ChatTurn("user", [new TextPart("during user")], 5000),
            new ChatTurn("assistant", [new TextPart("during answer")], 5001));
        bgStore.Release(key);
        gate.Set();
        await WaitIdle();
        var after = await bgStore.AcquireAsync(key);
        Check(after.Summary == "bg summary" && after.Turns.Count == 66 &&
            after.Turns.Take(64).Select(bgStore.Fingerprint).SequenceEqual(keptBefore) &&
            after.Turns[^1].Parts.OfType<TextPart>().Single().Text == "during answer",
            "Background compaction must write once, keep the recent turns byte-identical and keep pairs appended meanwhile.");
        bgStore.Release(key);
        Check(bgHandler.Requests.Count == 1, "Background compaction must summarize once.");

        gate.Reset();
        var clearedKey = new ConversationKey("bg", ChatScene.Group, "cleared", "u");
        await Seed(clearedKey);
        Invoke(bgPlugin, "ScheduleBackgroundCompaction", clearedKey, primary);
        Check(await entered.WaitAsync(TimeSpan.FromSeconds(10)), "Second background compaction must start.");
        bgStore.Clear(clearedKey, DateTimeOffset.UtcNow);
        gate.Set();
        await WaitIdle();
        var cleared = await bgStore.AcquireAsync(clearedKey);
        Check(cleared.Summary is null && cleared.Turns.Count == 0, "A #clear during background compaction must not be undone by its result.");
        bgStore.Release(clearedKey);
    }
    finally { Directory.Delete(root, recursive: true); }
    Console.WriteLine("PASS: background compaction keeps chats unblocked, writes once, keeps recent turns and respects #clear");
}

// 闲置压缩：闲置够久且超过阈值的会话在后台压缩，保留更多原文；被压缩的原文进归档，search_history 能查回原话。
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-idle-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var upgraded = new PluginConfig();
        upgraded.History.CompactPrompt = HistorySection.FixedLengthCompactPrompt;
        typeof(AiChatPlugin).GetMethod("UpgradeLegacyDefaults", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!
            .Invoke(typeof(AiChatPlugin).GetMethod("UpgradeLegacyDefaults", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!.IsStatic ? null : new AiChatPlugin(), [upgraded]);
        Check(upgraded.History.CompactPrompt == HistorySection.DefaultCompactPrompt && !HistorySection.DefaultCompactPrompt.Contains("800"),
            "The old fixed 800-character compact prompt must upgrade to the budget-scaled default.");

        var idleConfig = new PluginConfig();
        idleConfig.History.MaxTurns = 0;
        idleConfig.ToolUse.Memory.Enabled = false;
        idleConfig.Models.Add(primary);
        var idlePlugin = new AiChatPlugin();
        Set(idlePlugin, "_config", idleConfig);
        var idleStore = new ConversationStore(root, true);
        Set(idlePlugin, "_conversations", idleStore);
        var activityPath = Path.Combine(root, "activity.json");
        var activity = new ConversationActivity(activityPath);
        Set(idlePlugin, "_activity", activity);
        var idleHandler = new StubHandler(_ => Completion("idle summary"));
        using var idleClient = Client(idleHandler);
        Set(idlePlugin, "_openAi", idleClient);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        idlePlugin.IdleClock = () => now;
        var start = now.AddHours(-3).ToUnixTimeMilliseconds();

        async Task<ConversationKey> SeedIdle(string peer, int pairs)
        {
            var key = new ConversationKey("idle", ChatScene.Group, peer, "u");
            var seed = new ConversationState(key);
            for (var i = 0; i < pairs * 2; i++)
                seed.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant",
                    [new TextPart((i % 2 == 0 ? "问题" : "回答") + $"#{i}# " + new string('字', 1000))], start + i * 1000L));
            await idleStore.RewriteAsync(seed, throwOnFailure: true);
            return key;
        }
        // 60 对约 12 万 Token：超过闲置阈值 8 万，但低于 180K 预算的 75%，普通压缩不会触发。
        var bigKey = await SeedIdle("big", 60);
        var smallKey = await SeedIdle("small", 20);
        var activeKey = await SeedIdle("active", 60);
        var bigBefore = await idleStore.AcquireAsync(bigKey);
        Check(!(bool)Invoke(idlePlugin, "NeedsCompaction", bigBefore) && idlePlugin.NeedsIdleCompaction(bigBefore),
            "A 120K history under a 180K budget needs idle compaction but not regular compaction.");
        idleStore.Release(bigKey);
        activity.Touch(bigKey, "primary", now.AddMinutes(-61));
        activity.Touch(smallKey, "primary", now.AddMinutes(-90));
        activity.Touch(activeKey, "primary", now.AddMinutes(-10));

        await idlePlugin.RunIdleMaintenanceAsync(CancellationToken.None);
        var big = await idleStore.AcquireAsync(bigKey);
        var keptTokens = big.Turns.Sum(turn => turn.Parts.OfType<TextPart>().Sum(part => ShiroBot.AiChatPlugin.Usage.TokenEstimate.Text(part.Text)));
        Check(big.Summary == "idle summary" && big.Turns.Count is > 16 and < 30 && big.Turns[0].Role == "user" && keptTokens <= 24_000,
            $"Idle compaction must keep about 24K recent tokens at a turn boundary (kept {big.Turns.Count} turns, {keptTokens} tokens).");
        var keptCount = big.Turns.Count;
        idleStore.Release(bigKey);
        var small = await idleStore.AcquireAsync(smallKey);
        Check(small.Summary is null && small.Turns.Count == 40, "Conversations under the idle threshold must not be compacted.");
        idleStore.Release(smallKey);
        var active = await idleStore.AcquireAsync(activeKey);
        Check(active.Summary is null && active.Turns.Count == 120, "Recently active conversations must not be compacted.");
        idleStore.Release(activeKey);
        Check(activity.Count == 1, "Handled idle conversations leave the activity record; the active one stays.");
        var firstInput = idleHandler.Requests[0].GetProperty("messages")[1].GetProperty("content").GetString()!;
        Check(firstInput.Contains("历史摘要总长度控制在 3000 字以内"), "A 180K budget must allow a 3000-character summary.");
        var requestCount = idleHandler.Requests.Count;
        await idlePlugin.RunIdleMaintenanceAsync(CancellationToken.None);
        Check(idleHandler.Requests.Count == requestCount, "Each idle period is compacted at most once.");

        var archived = idleStore.ReadArchive(bigKey);
        Check(archived.Count == 120 - keptCount && HistorySearchTool.Transcript(archived[0]).StartsWith("问题#0#"),
            "Compacted turns must be archived in order before being removed from the conversation.");
        await idleStore.AppendArchiveAsync(bigKey, archived.Take(2).ToList());
        Check(idleStore.ReadArchive(bigKey).Count == archived.Count, "Archive lines written twice by a retried compaction are read once.");

        var search = new HistorySearchTool(idleStore, bigKey);
        var hit = await search.ExecuteAsync("{\"query\":\"#2# 问题\"}");
        Check(hit.Contains("找到 1 条") && hit.Contains("问题#2#") && hit.Contains("↳ 你的回复: 回答#3#"),
            "All keywords must match and a user message comes with the reply that followed it: " + hit[..Math.Min(200, hit.Length)]);
        var loose = await search.ExecuteAsync("{\"query\":\"#2# 不存在的词\"}");
        Check(loose.Contains("任一关键词") && loose.Contains("问题#2#"), "Without an all-keyword match, any-keyword matches are returned with a note.");
        var firstMinute = DateTimeOffset.FromUnixTimeMilliseconds(start).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var nextMinute = DateTimeOffset.FromUnixTimeMilliseconds(start + 60_000).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var ranged = await search.ExecuteAsync($"{{\"since\":\"{firstMinute}\",\"until\":\"{nextMinute}\",\"limit\":3}}");
        Check(ranged.Contains("找到 61 条，显示最近 3 条") && ranged.Contains("#60#") && !ranged.Contains("#57#"),
            "Date ranges are inclusive and the most recent matches are shown in order: " + ranged[..Math.Min(200, ranged.Length)]);
        Check((await new HistorySearchTool(idleStore, smallKey).ExecuteAsync("{\"query\":\"问题\"}")).Contains("归档是空的")
            && (await search.ExecuteAsync("{}")).Contains("Provide query"), "Empty archives and empty queries get a clear answer.");

        var capped = await new HistorySearchTool(idleStore, bigKey, maxResults: 5).ExecuteAsync("{\"query\":\"问题\"}");
        Check(capped.Contains("显示最近 5 条") && capped.Contains("问题#") , "The configured result count is the default and the cap.");
        var shortOutput = await new HistorySearchTool(idleStore, bigKey, maxResults: 50, maxChars: 2000).ExecuteAsync("{\"query\":\"问题\"}");
        Check(shortOutput.Length < 2200 && shortOutput.Contains("结果过长"), "The configured character cap bounds the output.");

        // 大归档：逐行粗筛，中文（落盘为 \uXXXX）、英文大小写和需要转义的字符都能命中，结果只取最近的几条。
        var largeKey = new ConversationKey("idle", ChatScene.Group, "large", "u");
        var largeTurns = new List<ChatTurn>();
        for (var i = 0; i < 20_000; i++)
            largeTurns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant",
                [new TextPart(i == 12_346 ? "Deploy <v2> 部署完成 marker" : $"普通消息 {i} " + new string('字', 300))], start + i * 1000L));
        await idleStore.AppendArchiveAsync(largeKey, largeTurns);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = await new HistorySearchTool(idleStore, largeKey).ExecuteAsync("{\"query\":\"deploy <V2> 部署\"}");
        watch.Stop();
        Check(found.Contains("找到 1 条") && found.Contains("Deploy <v2> 部署完成"),
            "Escaped CJK, case-insensitive ASCII and JSON-escaped characters must all match: " + found[..Math.Min(200, found.Length)]);
        Check(watch.Elapsed < TimeSpan.FromSeconds(5), $"Searching a 20K-line archive must stay fast ({watch.ElapsedMilliseconds} ms).");
        // 防止退化：在原始字节上粗筛时，查询的分配量与归档大小无关（逐行转字符串会分配约 2 倍文件大小）。
        var largeFile = new FileInfo(Path.Combine(root, "data", "conversations", largeKey.ToFileSafeString() + ".archive.jsonl")).Length;
        var largeTool = new HistorySearchTool(idleStore, largeKey);
        largeTool.Search(["部署完成"], null, null, 30);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var rare = largeTool.Search(["部署完成"], null, null, 30);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Check(rare.Total == 1 && allocated < Math.Min(4L << 20, largeFile / 8),
            $"A rare-keyword search over a {largeFile >> 20} MB archive must allocate under 4 MB (allocated {allocated >> 10} KB).");
        // 内存要能回落：查询结束、完整 GC 后不留任何东西；超长行用到的大缓冲区不进共享池（共享池会一直留着）。
        static long Survivors(Action action)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var before = GC.GetTotalMemory(true);
            action();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            return GC.GetTotalMemory(true) - before;
        }
        var survived = Survivors(() => largeTool.Search(["普通消息"], null, null, 30));
        Check(survived < 1L << 20, $"After a search and a full GC nothing may stay alive (survived {survived >> 10} KB).");
        var hugeKey = new ConversationKey("idle", ChatScene.Group, "huge", "u");
        await idleStore.AppendArchiveAsync(hugeKey, [new ChatTurn("user", [new TextPart(new string('长', 3_000_000))], start)]);
        var hugeTool = new HistorySearchTool(idleStore, hugeKey);
        // 不预热：这么大的缓冲区之前从没借过，若这次被放进共享池，就会算进存活量。
        var hugeSurvived = Survivors(() => hugeTool.Search(["zzzz"], null, null, 30));
        Check(hugeSurvived < 2L << 20,
            $"Buffers grown for an 18 MB line must not stay in the shared pool after the search (survived {hugeSurvived >> 10} KB).");
        var latest = await new HistorySearchTool(idleStore, largeKey, maxResults: 3).ExecuteAsync("{\"query\":\"普通消息\"}");
        Check(latest.Contains("找到 19999 条，显示最近 3 条") && latest.Contains("普通消息 19999") && !latest.Contains("普通消息 19996 "),
            "Only the most recent matches are kept while streaming.");

        // 对照测试：流式字节检索与“整个读进来、逐条解析”的结果必须完全一致。
        {
            var diffKey = new ConversationKey("idle", ChatScene.Group, "diff", "u");
            var diffTurns = new List<ChatTurn>();
            string[] samples =
            [
                "Deploy 新版本 <v2> 已上线", "DEPLOY 回滚了", "deploy 再次部署", "引号 \"quoted\" 和反斜杠 C:\\path", "表情 😀 很开心",
                "Österreich 和 österreich", "时间 a:b 格式", "[x] 方括号", "纯中文 部署 完成", "数字 12345 和 v2", "混合 Deploy部署"
            ];
            for (var i = 0; i < 400; i++)
            {
                ChatPart[] parts = (i % 13) switch
                {
                    0 => [new TextPart(samples[i % samples.Length]), new ImagePart("/tmp/aichat-diff.png", "image/png", 3)],
                    1 => [new FileTextPart("报告.txt", 10, "文件内容 deploy 部署 " + i, false)],
                    2 => [new FileMetaPart("数据.bin", 20, null)],
                    3 => [new TextPart(ToolCallRecord.Prefix + "web_search（部署）→ deploy]"), new TextPart("查到了 " + samples[i % samples.Length])],
                    4 => [new TextPart(new string('长', 70_000) + " 超长行 deploy")],
                    _ => [new TextPart(samples[i % samples.Length] + " #" + i)]
                };
                diffTurns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", parts, start + i * 60_000L));
            }
            await idleStore.AppendArchiveAsync(diffKey, diffTurns);
            await idleStore.AppendArchiveAsync(diffKey, diffTurns.Skip(100).Take(30).ToList());
            var diffPath = Path.Combine(root, "data", "conversations", diffKey.ToFileSafeString() + ".archive.jsonl");
            File.AppendAllText(diffPath, "\n   \nnot json at all\r\n");
            await idleStore.AppendArchiveAsync(diffKey, [new ChatTurn("user", [new TextPart("最后 一条 Deploy")], start + 500 * 60_000L)]);

            // 参考实现：按文本行读取、去重、逐条解析、排序后筛选（与最初的实现相同）。
            var reference = File.ReadAllLines(diffPath).Select(line => line.TrimEnd('\r')).Where(line => !string.IsNullOrWhiteSpace(line)).Distinct()
                .Select(line => idleStore.ParseArchiveLine(System.Text.Encoding.UTF8.GetBytes(line))).OfType<ChatTurn>()
                .OrderBy(turn => turn.Timestamp).ToList();
            string Describe(IEnumerable<(ChatTurn Turn, string Text, string? Reply)> items) =>
                string.Join("\n", items.Select(item => $"{item.Turn.Timestamp}|{item.Turn.Role}|{item.Text}|{item.Reply}"));
            (long Total, bool Any, string Picked) Expected(string[] words, DateTimeOffset? from, DateTimeOffset? to, int limit)
            {
                var inRange = reference.Select((turn, index) => (Turn: turn, Index: index, Text: HistorySearchTool.Transcript(turn)))
                    .Where(item => item.Text.Length > 0
                        && (from is null || item.Turn.Timestamp >= from.Value.ToUnixTimeMilliseconds())
                        && (to is null || item.Turn.Timestamp <= to.Value.ToUnixTimeMilliseconds())).ToList();
                var matches = inRange.Where(item => words.All(word => item.Text.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
                var anyKeyword = false;
                if (matches.Count == 0 && words.Length > 1)
                {
                    matches = inRange.Where(item => words.Any(word => item.Text.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
                    anyKeyword = matches.Count > 0;
                }
                string? ReplyOf(int index) => reference[index].Role == "user" && index + 1 < reference.Count && reference[index + 1].Role == "assistant"
                    && HistorySearchTool.Transcript(reference[index + 1]) is { Length: > 0 } reply ? reply : null;
                return (matches.Count, anyKeyword, Describe(matches.TakeLast(limit).Select(item => (item.Turn, item.Text, ReplyOf(item.Index)))));
            }
            var diffTool = new HistorySearchTool(idleStore, diffKey);
            var queries = new (string Query, DateTimeOffset? From, DateTimeOffset? To, int Limit)[]
            {
                ("deploy", null, null, 30), ("DEPLOY", null, null, 5), ("Deploy 部署", null, null, 30), ("<v2>", null, null, 30),
                ("\"quoted\"", null, null, 30), ("C:\\path", null, null, 30), ("😀", null, null, 30), ("österreich", null, null, 30),
                ("ÖSTERREICH", null, null, 30), ("a:b", null, null, 30), ("[x]", null, null, 30), ("图片", null, null, 30),
                ("[图片]", null, null, 30), ("文件", null, null, 30), ("报告.txt", null, null, 30), ("数据.bin", null, null, 30),
                ("web_search", null, null, 30), ("查到了 不存在", null, null, 30), ("不存在 也不存在", null, null, 30), ("超长行", null, null, 3),
                ("v2 12345", null, null, 30), ("", DateTimeOffset.FromUnixTimeMilliseconds(start + 100 * 60_000L), DateTimeOffset.FromUnixTimeMilliseconds(start + 130 * 60_000L), 30),
                ("deploy", DateTimeOffset.FromUnixTimeMilliseconds(start + 200 * 60_000L), null, 7), ("最后", null, null, 1), ("部署", null, DateTimeOffset.FromUnixTimeMilliseconds(start + 50 * 60_000L), 30)
            };
            foreach (var (query, from, to, limit) in queries)
            {
                var words = HistorySearchTool.SplitKeywords(query);
                var actual = diffTool.Search(words, from, to, limit);
                var expected = Expected(words, from, to, limit);
                var actualPicked = Describe(actual.Picked.Select(hit => (hit.Turn, hit.Text, hit.Reply)));
                Check(actual.Total == expected.Total && actual.AnyKeyword == expected.Any && actualPicked == expected.Picked,
                    $"Streaming search must match the full-parse reference for \"{query}\" (got {actual.Total}, expected {expected.Total}).");
            }
            Check(diffTool.Search(["deploy"], null, null, 30).Total > 0 && diffTool.Search(["图片"], null, null, 30).Total > 0
                && diffTool.Search(["österreich"], null, null, 30).Total > 0, "The differential queries must actually find something.");
        }

        var oldKey = new ConversationKey("idle", ChatScene.Group, "old", "u");
        await idleStore.AppendArchiveAsync(oldKey, [
            new ChatTurn("user", [new TextPart("很久以前")], now.AddDays(-120).ToUnixTimeMilliseconds()),
            new ChatTurn("user", [new TextPart("最近")], now.AddDays(-1).ToUnixTimeMilliseconds())]);
        var largeBefore = idleStore.ReadArchive(largeKey).Count;
        Check(idleStore.PruneArchives(now.AddDays(-90)) == 1 && idleStore.ReadArchive(oldKey).Single().Parts.OfType<TextPart>().Single().Text == "最近"
            && idleStore.ReadArchive(largeKey).Count == largeBefore,
            "Archive retention removes only lines older than the cutoff and skips archives that start after it.");
        idleStore.Clear(bigKey, now);
        Check(idleStore.ReadArchive(bigKey).Count == 0, "#clear must delete the archive too.");

        activity.Save();
        Check(new ConversationActivity(activityPath).TakeIdle(now.AddHours(2), TimeSpan.FromMinutes(60)).Single().Key == activeKey,
            "Activity records survive a restart so idle conversations are still found.");
    }
    finally { Directory.Delete(root, recursive: true); }
    Console.WriteLine("PASS: idle compaction, archived originals, search_history, archive retention and #clear");
}

// Compaction extracts long-term facts into the memory notebook and refreshes the cached snapshot.
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-compact-memory-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var (toolUse, memoryOn, maxTurns, maxTokens) = (config.ToolUse.Enabled, config.ToolUse.Memory.Enabled, config.History.MaxTurns, config.History.MaxTokens);
    try
    {
        config.ToolUse.Enabled = true;
        config.ToolUse.Memory.Enabled = true;
        config.History.MaxTurns = 4;
        config.History.MaxTokens = 128000;
        var memoryStore = new MemoryNotebookStore(root);
        var memoryStoreField = typeof(AiChatPlugin).GetField("_memory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previousMemory = memoryStoreField.GetValue(plugin);
        Set(plugin, "_memory", memoryStore);
        var memStore = new ConversationStore(root, true);
        Set(plugin, "_conversations", memStore);
        var memKey = new ConversationKey("mem", ChatScene.Group, "g", "u");
        await memoryStore.UpdateAsync(memKey, entries => { entries.Add(new MemoryEntry("m1", "alice 喜欢猫", DateTimeOffset.UtcNow)); return (true, ""); });
        var memState = await memStore.AcquireAsync(memKey);
        for (var i = 0; i < 10; i++) memState.Turns.Add(new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart($"round {i}")], i));
        var memoryHandler = new StubHandler(_ => Completion(
            "<summary>\nmerged summary\n</summary>\n<memory>\n" +
            """{"add":["bob 是程序员","alice 喜欢猫和狗",""],"update":[{"id":"m1","text":"alice 喜欢猫和狗"},{"id":"m9","text":"不存在"}]}""" +
            "\n</memory>"));
        using (var memoryClient = Client(memoryHandler))
        {
            Set(plugin, "_openAi", memoryClient);
            Check((bool)await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", memState, primary, CancellationToken.None),
                "Compaction with memory extraction must succeed.");
        }
        memStore.Release(memKey);
        var memInput = memoryHandler.Requests.Single().GetProperty("messages")[1].GetProperty("content").GetString()!;
        Check(memInput.Contains("【现有记忆本】") && memInput.Contains("#m1 alice 喜欢猫") && memInput.Contains("<memory>"),
            "Compaction must send the current notebook and ask for memory changes.");
        var notebook = await memoryStore.LoadAsync(memKey);
        Check(memState.Summary == "merged summary" &&
            notebook.Select(e => (e.Id, e.Text)).SequenceEqual([("m1", "alice 喜欢猫和狗"), ("m2", "bob 是程序员")]),
            "Compaction must store only the summary, update existing ids, skip duplicates, empty text and unknown ids.");
        Check(memState.MemorySnapshot!.SequenceEqual(notebook), "Compaction must refresh the in-memory snapshot.");
        var memReloaded = await memStore.AcquireAsync(memKey);
        memStore.Release(memKey);
        Check(memReloaded.Summary == "merged summary" && memReloaded.MemorySnapshot!.SequenceEqual(notebook) && memReloaded.Turns.Count == 2,
            "The snapshot must persist with the compacted history.");

        var changed = notebook.Where(e => e.Id != "m2").Append(new MemoryEntry("m3", "carol 住在上海", DateTimeOffset.UtcNow)).ToList();
        var changes = MemoryNotebookStore.FormatChanges(notebook, changed);
        Check(MemoryNotebookStore.FormatChanges(notebook, notebook) == "" && changes.Contains("#m3 carol 住在上海") &&
            changes.Contains("已删除：#m2") && !changes.Contains("#m1"), "Memory changes must list only additions, edits and deletions since the snapshot.");
        Check(AiChatPlugin.SplitCompactResponse("plain summary") == ("plain summary", null),
            "An untagged compaction response must be used as the summary without memory changes.");
        memoryStoreField.SetValue(plugin, previousMemory);
    }
    finally
    {
        (config.ToolUse.Enabled, config.ToolUse.Memory.Enabled, config.History.MaxTurns, config.History.MaxTokens) = (toolUse, memoryOn, maxTurns, maxTokens);
        Directory.Delete(root, recursive: true);
    }
    Console.WriteLine("PASS: compaction extracts memory notes, skips duplicates and refreshes the persisted snapshot");
}

// Generated images are recorded as program notes so models call imagegen instead of imitating the record.
{
    var legacy = new ChatTurn("assistant", [new TextPart("[生成图片：a cute piglet]"), new ImagePart("cache/p.png", "image/png", 10)], 1);
    var upgraded = ConversationStore.UpgradeGeneratedImageRecord(legacy);
    var written = new ChatTurn("assistant", [new TextPart("[生成图片：模型自己写的文字]")], 2);
    Check(upgraded.Parts[0] is TextPart { Text: var record } && record == ImagePart.GeneratedRecord("a cute piglet") &&
        record.StartsWith("[程序记录：imagegen 工具已生成") && upgraded.Parts[1] is ImagePart &&
        ReferenceEquals(ConversationStore.UpgradeGeneratedImageRecord(written), written) &&
        ConversationStore.UpgradeGeneratedImageRecord(upgraded).Parts[0] is TextPart { Text: var again } && again == record,
        "Legacy generated-image records must become program notes; plain assistant text must stay untouched.");
    var root = Path.Combine(Path.GetTempPath(), "aichat-genrecord-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new ConversationStore(root, true);
        var key = new ConversationKey("gen", ChatScene.Group, "g", "u");
        var state = await store.AcquireAsync(key);
        state.Turns.AddRange([new ChatTurn("user", [new TextPart("画小猪")], 0), legacy]);
        await store.RewriteAsync(state, throwOnFailure: true);
        store.Release(key);
        var reloaded = await store.AcquireAsync(key);
        store.Release(key);
        Check(reloaded.Turns[1].Parts[0] is TextPart { Text: var loaded } && loaded == ImagePart.GeneratedRecord("a cute piglet"),
            "Loading history must upgrade stored legacy generated-image records.");
    }
    finally { Directory.Delete(root, true); }
    Console.WriteLine("PASS: generated images are recorded as program notes and legacy records are upgraded on load");
}

// Chunked compaction keeps the same retained boundary, halves chunks on context-length errors,
// saves partial progress and backs off silently after unfinished attempts.
{
    var root = Path.Combine(Path.GetTempPath(), "aichat-compact-chunks-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var saved = (config.ToolUse.Memory.Enabled, config.History.MaxTurns, config.History.MaxTokens,
        config.History.CompactModel, config.Default.FallbackModel, config.Default.RetryOnTimeoutDelayMs);
    try
    {
        config.ToolUse.Memory.Enabled = false;
        config.History.MaxTurns = 0;
        // 8000 预算推算出：保留 2000 tokens 原文，每块 2000 tokens（约 4 轮）。
        config.History.MaxTokens = 8000;
        config.History.CompactModel = "";
        config.Default.FallbackModel = "";
        config.Default.RetryOnTimeoutDelayMs = 100;
        var chunkStore = new ConversationStore(root, true);
        Set(plugin, "_conversations", chunkStore);
        List<ChatTurn> Rounds() => Enumerable.Range(0, 40)
            .Select(i => new ChatTurn(i % 2 == 0 ? "user" : "assistant", [new TextPart($"<r{i}>" + new string('文', 200))], i)).ToList();
        string Transcript(JsonElement request) => request.GetProperty("messages")[1].GetProperty("content").GetString()!;
        int[] Messages(JsonElement request) => Enumerable.Range(0, 40).Where(i => Transcript(request).Contains($"<r{i}>")).ToArray();
        async Task<ConversationState> Fresh(string id)
        {
            var key = new ConversationKey("chunk", ChatScene.Group, id, "u");
            var fresh = await chunkStore.AcquireAsync(key);
            chunkStore.Release(key);
            fresh.Turns.AddRange(Rounds());
            await chunkStore.RewriteAsync(fresh, throwOnFailure: true);
            return fresh;
        }
        static IEnumerable<string> Texts(IEnumerable<ChatTurn> turns) =>
            turns.Select(turn => turn.Role + ":" + string.Concat(turn.Parts.OfType<TextPart>().Select(part => part.Text)));
        async Task<ConversationState> Reload(ConversationKey key)
        {
            var reloaded = await chunkStore.AcquireAsync(key);
            chunkStore.Release(key);
            return reloaded;
        }

        // Same retained suffix as a single pass: 4 most recent rounds, older ones in 4-round chunks.
        var chunked = await Fresh("chunked");
        var original = chunked.Turns.ToList();
        var expectedKept = original.Skip((int)Invoke(plugin, "CountMessagesToCompact", original)).ToList();
        var chunkHandler = new StubHandler(_ => "");
        chunkHandler.Respond = _ => Completion($"summary {chunkHandler.Requests.Count}");
        using (var chunkClient = Client(chunkHandler))
        {
            Set(plugin, "_openAi", chunkClient);
            Check(await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", chunked, primary, CancellationToken.None), "Chunked compaction must succeed.");
        }
        Check(expectedKept.Count == 8 && chunked.Turns.SequenceEqual(expectedKept) && chunked.Summary == "summary 4",
            "Chunking must stop at the single-pass retained boundary instead of the trigger threshold.");
        Check(chunkHandler.Requests.Count == 4 && chunkHandler.Requests.Select((request, k) =>
                Messages(request).SequenceEqual(Enumerable.Range(k * 8, 8)) &&
                Transcript(request).Contains(k == 0 ? "（暂无）" : $"summary {k}")).All(ok => ok),
            "Each chunk must send only its own rounds and merge into the previous chunk's summary.");
        var chunkedReloaded = await Reload(chunked.Key);
        Check(chunkedReloaded.Summary == "summary 4" && Texts(chunkedReloaded.Turns).SequenceEqual(Texts(expectedKept)), "Chunked compaction must persist the final state.");

        // A context-length rejection halves the chunk and retries immediately.
        var halved = await Fresh("halved");
        var halvingHandler = new StubHandler(_ => "");
        halvingHandler.Status = _ => halvingHandler.Requests.Count == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        halvingHandler.Respond = _ => halvingHandler.Requests.Count == 1
            ? """{"error":{"message":"This model's maximum context length is 1000 tokens"}}"""
            : Completion("halved summary");
        using (var halvingClient = Client(halvingHandler))
        {
            Set(plugin, "_openAi", halvingClient);
            Check(await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", halved, primary, CancellationToken.None), "Halved compaction must succeed.");
        }
        Check(Messages(halvingHandler.Requests[0]).SequenceEqual(Enumerable.Range(0, 8)) &&
            Messages(halvingHandler.Requests[1]).SequenceEqual(Enumerable.Range(0, 4)) &&
            halvingHandler.Requests.Count == 9 && Texts(halved.Turns).SequenceEqual(Texts(expectedKept)),
            "A context-length error must retry the same oldest messages with half the chunk size.");
        Check(AiChatPlugin.IsContextLengthError(new UpstreamHttpException(HttpStatusCode.RequestEntityTooLarge, "")) &&
            !AiChatPlugin.IsContextLengthError(new UpstreamHttpException(HttpStatusCode.BadRequest, "invalid api key")) &&
            !AiChatPlugin.IsContextLengthError(new HttpRequestException("context")),
            "Only upstream rejections that look like oversized requests may shrink chunks.");

        // A failure after the first chunk keeps and persists the completed part.
        var partial = await Fresh("partial");
        var failing = false;
        var partialHandler = new StubHandler(_ => "");
        partialHandler.Status = _ => failing || partialHandler.Requests.Count > 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        partialHandler.Respond = _ => failing || partialHandler.Requests.Count > 1
            ? """{"error":{"message":"invalid request"}}""" : Completion("first chunk");
        using var partialClient = Client(partialHandler);
        Set(plugin, "_openAi", partialClient);
        Check(await (Task<bool>)Invoke(plugin, "TryCompactConversationAsync", partial, primary, CancellationToken.None) &&
            partial.Summary == "first chunk" && Texts(partial.Turns).SequenceEqual(Texts(original.Skip(8))) && partialHandler.Requests.Count == 2,
            "A failed later chunk must keep the completed chunk and report the rewritten history.");
        var partialReloaded = await Reload(partial.Key);
        Check(partialReloaded.Summary == "first chunk" && Texts(partialReloaded.Turns).SequenceEqual(Texts(original.Skip(8))), "Partial progress must be persisted.");

        // Unfinished compaction backs off per conversation without contacting upstream; success clears it.
        var now = DateTimeOffset.UtcNow;
        plugin.CompactionClock = () => now;
        failing = true;
        var before = partialHandler.Requests.Count;
        Check(!await (Task<bool>)Invoke(plugin, "CompactWithBackoffAsync", partial, primary, CancellationToken.None) &&
            partialHandler.Requests.Count == before + 1, "A failing attempt must contact upstream once.");
        await (Task<bool>)Invoke(plugin, "CompactWithBackoffAsync", partial, primary, CancellationToken.None);
        Check(partialHandler.Requests.Count == before + 1, "Compaction must be skipped during the backoff window.");
        now += TimeSpan.FromSeconds(61);
        await (Task<bool>)Invoke(plugin, "CompactWithBackoffAsync", partial, primary, CancellationToken.None);
        Check(partialHandler.Requests.Count == before + 2, "Compaction must retry after the first backoff step.");
        now += TimeSpan.FromMinutes(4);
        await (Task<bool>)Invoke(plugin, "CompactWithBackoffAsync", partial, primary, CancellationToken.None);
        Check(partialHandler.Requests.Count == before + 2, "Repeated failures must lengthen the backoff.");
        failing = false;
        partialHandler.Status = _ => HttpStatusCode.OK;
        partialHandler.Respond = _ => Completion("recovered");
        now += TimeSpan.FromMinutes(2);
        Check(await (Task<bool>)Invoke(plugin, "CompactWithBackoffAsync", partial, primary, CancellationToken.None) &&
            partial.Summary == "recovered" && Texts(partial.Turns).SequenceEqual(Texts(expectedKept)),
            "Compaction must resume from saved progress after the backoff and reach the same boundary.");
        var backoffs = (System.Collections.IDictionary)typeof(AiChatPlugin).GetField("_compactionBackoff", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(plugin)!;
        Check(backoffs.Count == 0, "Successful compaction must clear the backoff.");
        plugin.CompactionClock = () => DateTimeOffset.UtcNow;

        var urgent = new ConversationState(new ConversationKey("chunk", ChatScene.Group, "urgent", "u"));
        urgent.Turns.AddRange(Rounds().Take(32));
        Check((bool)Invoke(plugin, "NeedsCompaction", urgent) && !(bool)Invoke(plugin, "NeedsUrgentCompaction", urgent),
            "History between 75% and 100% of the budget must compact after the reply, not before it.");
        urgent.Turns.AddRange(Rounds());
        Check((bool)Invoke(plugin, "NeedsUrgentCompaction", urgent), "History over the budget must compact before the reply.");
    }
    finally
    {
        (config.ToolUse.Memory.Enabled, config.History.MaxTurns, config.History.MaxTokens,
            config.History.CompactModel, config.Default.FallbackModel, config.Default.RetryOnTimeoutDelayMs) = saved;
        Directory.Delete(root, recursive: true);
    }
    Console.WriteLine("PASS: chunked compaction boundary, context-length halving, partial progress and silent backoff");
}

var messageContext = DispatchProxy.Create<IMessageContext, TestProxy>();
var context = DispatchProxy.Create<IBotContext, TestProxy>();
((TestProxy)(object)context).Call = (method, _) => method.Name == "get_Message" ? messageContext : throw new NotSupportedException();
typeof(PluginBase).GetProperty("Context", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, context);
MethodInfo? sentMethod = null;
object?[] sentArgs = [];
((TestProxy)(object)messageContext).Call = (method, args) => { sentMethod = method; sentArgs = args!; return Task.FromResult(new SentMessage("sent")); };
var message = new MessageEvent { Platform = "qq", SelfId = "123", MessageId = "1", Channel = Channel.Group("456"), Sender = new User("789"), Segments = [] };
config.Behaviour.FoldAboveChars = 2;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "中😀文");
Check(sentMethod!.Name == "SendMessageAsync" && ((IReadOnlyList<MessageSegment>)sentArgs[1]!).OfType<RawSegment>().Single().Payload is QOutgoingForward forward && forward.Messages.Single().Segments.OfType<QOutgoingText>().Single().Text == "中😀文", "Long QQ reply must fold and retain full text.");
var folded = (QOutgoingForward)((IReadOnlyList<MessageSegment>)sentArgs[1]!).OfType<RawSegment>().Single().Payload;
Check(folded.Preview!.Single() == "中😀文" && folded.Summary == "点击查看全部", "Folded card must preview actual reply text and show the requested footer.");
var preview = (string)typeof(AiChatPlugin).GetMethod("CreateReplyPreview", BindingFlags.Static | BindingFlags.NonPublic)!
    .Invoke(null, [string.Concat(Enumerable.Repeat("😀", 121)) + "\ncontinued"])!;
Check(preview.EnumerateRunes().Count() == 121 && preview.EndsWith('…'), "Preview must truncate without splitting Unicode characters.");
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "中😀");
Check(sentMethod!.Name == "QuoteReplyAsync", "Unicode character count at threshold must not fold.");
await (Task)Invoke(plugin, "ReplyAssistantAsync", message with { Platform = "discord" }, true, "long text");
Check(sentMethod!.Name == "QuoteReplyAsync", "Other platforms must retain ordinary replies.");
config.Behaviour.FoldAboveChars = 0;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "long text");
Check(sentMethod!.Name == "QuoteReplyAsync", "Zero threshold must disable folding.");
config.Behaviour.FoldAboveChars = 2;
var sends = new List<string>();
((TestProxy)(object)messageContext).Call = (method, _) =>
{
    sends.Add(method.Name);
    return Task.FromResult(new SentMessage(method.Name == "SendMessageAsync" ? "" : "sent"));
};
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "long text");
Check(sends.SequenceEqual(["SendMessageAsync", "QuoteReplyAsync"]), "Unsupported or failed forwards must fall back to ordinary text.");
Console.WriteLine("PASS: folded payload, Unicode boundary, other platforms, disabled folding and send failure fallback");

((TestProxy)(object)messageContext).Call = (method, args) =>
{
    sentMethod = method; sentArgs = args!;
    return Task.FromResult(new SentMessage("sent"));
};
config.Behaviour.ReplyWithMention = true;
config.Behaviour.FoldAboveChars = 0;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "answer");
var mentionSegments = (IReadOnlyList<MessageSegment>)sentArgs[1]!;
Check(sentMethod!.Name == "QuoteReplyAsync" && mentionSegments[0] is MentionSegment { UserId: "789" } &&
    mentionSegments.OfType<TextSegment>().Single().Text == " answer", "Mention and quote must be compatible, with mention before text.");
config.Behaviour.ReplyWithQuote = false;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "answer");
Check(sentMethod!.Name == "ReplyAsync" && ((IReadOnlyList<MessageSegment>)sentArgs[1]!)[0] is MentionSegment,
    "Mention must also work without quote.");
config.Behaviour.FoldAboveChars = 2;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message, true, "folded answer");
mentionSegments = (IReadOnlyList<MessageSegment>)sentArgs[1]!;
Check(sentMethod!.Name == "SendMessageAsync" && mentionSegments[0] is MentionSegment &&
    mentionSegments.OfType<RawSegment>().Single().Payload is QOutgoingForward,
    "Folded card must mention the sender outside the forwarded content.");
await (Task)Invoke(plugin, "ReplyAssistantAsync", message with { Channel = Channel.Direct("789") }, false, "answer");
Check(sentMethod!.Name == "SendMessageAsync" && !((IReadOnlyList<MessageSegment>)sentArgs[1]!).OfType<MentionSegment>().Any(),
    "Private folded cards must not contain a mention.");
config.Behaviour.FoldAboveChars = 0;
await (Task)Invoke(plugin, "ReplyAssistantAsync", message with { Channel = Channel.Direct("789") }, false, "answer");
Check(sentMethod!.Name == "ReplyAsync" && sentArgs[1] is string, "Private replies must not contain a mention.");
Console.WriteLine("PASS: mention with/without quote, folded-card mention and no mention in private replies");

config.Behaviour.AutoReplyDirectMessages = false;
Set(plugin, "_config", config);
var direct = message with { Channel = Channel.Direct("789"), Segments = [new TextSegment("你好")] };
Check(!(bool)Invoke(plugin, "ShouldAutoReplyDirectMessage", direct), "Private auto reply must default off.");
config.Behaviour.AutoReplyDirectMessages = true;
Check((bool)Invoke(plugin, "ShouldAutoReplyDirectMessage", direct), "Ordinary private text must auto reply when enabled.");
Check((bool)Invoke(plugin, "ShouldAutoReplyDirectMessage", direct with { Segments = [new ImageSegment("https://example.invalid/image")] }),
    "Private images must not require a text prefix.");
foreach (var command in new[] { "#ai question", "#clear", "  #unknown", "/help" })
    Check(!(bool)Invoke(plugin, "ShouldAutoReplyDirectMessage", direct with { Segments = [new TextSegment(command)] }),
        "Commands must not enter the auto reply route.");
Check(!(bool)Invoke(plugin, "ShouldAutoReplyDirectMessage", message), "Group messages must not trigger private auto reply.");
Console.WriteLine("PASS: private auto reply switch, ordinary text and image triggers, group and command exclusions");

Check(config.Permissions.ClearAdminOnly && typeof(PermissionsSection).GetProperty("AllowUsers") is null && typeof(PermissionsSection).GetProperty("DenyUsers") is null,
    "Only administrative restrictions remain; clear defaults to admin-only.");
config.OwnerPrompt.Template = "";
var identityBase = (string)Invoke(plugin, "ApplyOwnerPrompt", "base prompt");
Check(identityBase.StartsWith("base prompt\n[身份标记规则"), "Identity metadata rules must always be present.");
config.OwnerPrompt.Template = "主人是 789，QQ 123456，机器人使用 ShiroBot。{自定义文字}\n第二行";
var identity = (string)Invoke(plugin, "ApplyOwnerPrompt", "base prompt");
Check(identity == identityBase + "\n" + config.OwnerPrompt.Template, "Owner text must be appended verbatim, including braces and newlines.");
var admin = false;
((TestProxy)(object)context).Call = (method, _) => method.Name switch { "IsAdmin" => admin, "get_Message" => messageContext, "get_InstanceId" => "test", _ => throw new NotSupportedException() };
Check(!await (Task<bool>)Invoke(plugin, "CanClearAsync", direct) && !await (Task<bool>)Invoke(plugin, "CanClearAsync", message),
    "Owner prompt identity must not grant clear permissions in direct or group messages.");
// Shared group clearing is guarded; private conversations are owned by their user.
var guardRoot = Path.Combine(Path.GetTempPath(), "aichat-clear-" + Guid.NewGuid().ToString("N"));
Set(plugin, "_userSettings", new UserSettingsStore(guardRoot));
var originalMode = config.Default.DefaultChatMode;
config.Default.DefaultChatMode = "shared";
try { await (Task)Invoke(plugin, "HandleGroupClearAsync", message); }
finally { config.Default.DefaultChatMode = originalMode; Directory.Delete(guardRoot, true); }
admin = true;
Check(await (Task<bool>)Invoke(plugin, "CanClearAsync", direct), "Host administrator must be allowed.");
admin = false; config.Permissions.ClearAdminOnly = false;
Check(await (Task<bool>)Invoke(plugin, "CanClearAsync", direct), "Disabled restriction must allow clearing personal conversations.");
config.Permissions.ClearAdminOnly = true; config.OwnerPrompt.Template = "";
Console.WriteLine("PASS: route-only access config, admin clear guard before mutation, optional owner template and no prompt-based privilege grants");

CollectibleSerializationChecks.Run();
await MemoryStreamingChecks.RunAsync();
await UsageChecks.RunAsync();
await DisabledToolCommandChecks.RunAsync();
{
    var imagePolicyPlugin = new AiChatPlugin();
    var imagePolicyConfig = new PluginConfig();
    Set(imagePolicyPlugin, "_config", imagePolicyConfig);
    var image = new ImagePart(null, "image/png", 3, [1, 2, 3]);
    var history = Enumerable.Range(0, 12).Select(i => new ChatTurn("user", [new TextPart($"消息{i}"), image], i)).ToList();
    var current = new ChatTurn("user", [new TextPart("当前"), image], 99);
    var first = imagePolicyPlugin.BuildVisionMessages("stable", history, current, true);
    Check(first.Count == history.Count + 2 && first.Take(history.Count + 1).All(message => !message.HasImage) && first[^1].HasImage,
        "History images must be absent from the stable text prefix.");
    Check(first[^1].Role == "user" && first[^1].Segments[0].Text == "当前",
        "Images must be appended to the current user message, not sent as an extra trailing message.");
    Check(first.SelectMany(message => message.Segments).Count(segment => segment.Kind == SegmentKind.Image) == 1,
        "By default only current/quoted images are resent.");
    Check(!imagePolicyPlugin.BuildVisionMessages("stable", history, current, false).Any(message => message.HasImage),
        "Non-vision fallback must never receive image payloads.");
    imagePolicyConfig.History.ImageMemoryTurns = 12;
    imagePolicyConfig.History.MaxImagesPerRequest = 2;
    var expanded = imagePolicyPlugin.BuildVisionMessages("stable", history, current, true);
    Check(expanded.SelectMany(message => message.Segments).Count(segment => segment.Kind == SegmentKind.Image) == 2,
        "Image memory must obey the request cap.");
    Check(expanded[^1].HasImage && expanded[^2].HasImage && !expanded[1].HasImage
        && expanded[1].Segments.Any(segment => segment.Text == ImagePart.NotAttachedPlaceholder),
        "With image memory on, images stay in their own messages and older ones become placeholders in place.");
    Check(!imagePolicyPlugin.BuildVisionMessages("stable", history, current, false).Any(message => message.HasImage),
        "Non-vision fallback must never receive image payloads with image memory on.");

    // 多轮模拟：记忆 1 轮、上限 4 张，8 张图分布在 12 轮里。旧做法每轮都把上一轮的图挪到末尾重发，
    // 带图的轮次每次都断前缀；现在只在图片总数推过上限时成批前移，断的次数远少于带图轮数。
    imagePolicyConfig.History.ImageMemoryTurns = 1;
    imagePolicyConfig.History.MaxImagesPerRequest = 4;
    var tail = new List<ChatPart> { new TextPart("[会话上下文]") };
    var simulated = new List<ChatTurn>();
    List<ChatMessageDescriptor>? previous = null;
    var breaks = 0;
    var previousHadImage = false;
    for (var turnNo = 0; turnNo < 12; turnNo++)
    {
        var withImage = turnNo % 3 != 2;
        var user = new ChatTurn("user", withImage ? [new TextPart($"消息{turnNo}"), image] : [new TextPart($"消息{turnNo}")], turnNo * 10);
        var sent = imagePolicyPlugin.BuildVisionMessages("stable", simulated, user, true, tail);
        Check(sent.Sum(message => message.Segments.Count(segment => segment.Kind == SegmentKind.Image)) <= 4, "Inline images must obey the request cap.");
        Check(!sent[^1].HasImage && sent[^2].HasImage == withImage, "Current images stay in the current message; request-only context carries none.");
        Check(!previousHadImage || sent[^4].HasImage, "Images from the remembered previous turn must still be sent.");
        if (previous is not null
            && !Enumerable.Range(0, previous.Count - 1).All(i => JsonSerializer.Serialize(previous[i]) == JsonSerializer.Serialize(sent[i])))
            breaks++;
        previous = sent;
        previousHadImage = withImage;
        simulated.Add(user);
        simulated.Add(new ChatTurn("assistant", [new TextPart($"回复{turnNo}")], turnNo * 10 + 1));
    }
    Check(breaks == 2, $"Expired images must leave in batches (expected 2 prefix breaks for 8 images, got {breaks}).");
    imagePolicyConfig.History.ImageMemoryTurns = 0;
    imagePolicyConfig.History.MaxImagesPerRequest = 4;
    Console.WriteLine("PASS: image eviction, inline image memory and batched expiry keep the prefix stable");
    var extras = new List<ChatPart> { new TextPart("[会话上下文: 群=测试群/100000; 用户=张三/123456]") };
    var split = imagePolicyPlugin.BuildVisionMessages("stable", history, current, true, extras);
    Check(split.Count == history.Count + 3 && split[^2].Role == "user" && !split[^2].HasImage
        && split[^1].Role == "user" && split[^1].Segments[0].Text!.StartsWith("[会话上下文") && split[^1].HasImage,
        "Request-only context and images must follow the current user message as a separate message.");
    var nextHistory = history.Append(current).Append(new ChatTurn("assistant", [new TextPart("好的")], 100)).ToList();
    var nextTurn = imagePolicyPlugin.BuildVisionMessages("stable", nextHistory, new ChatTurn("user", [new TextPart("下一条")], 101), true, extras);
    Check(JsonSerializer.Serialize(split[^2]) == JsonSerializer.Serialize(nextTurn[split.Count - 2]),
        "The current user message must serialize exactly as it will in the next turn's history.");
    Console.WriteLine("PASS: request-only context is a separate trailing message");

    var toolRecord = ToolCallRecord.Prefix + "web_search（天气）→ 晴]";
    var recordHistory = new List<ChatTurn>
    {
        new("user", [new TextPart("[张三/123456] 查下天气")], 1),
        new("assistant", [new TextPart(toolRecord), new TextPart("今天晴")], 2),
        new("assistant", [new TextPart(ImagePart.GeneratedRecord("a cat")), image], 3),
        new("user", [new TextPart("[李四/654321] 谢谢")], 4),
        new("assistant", [new TextPart(toolRecord), new TextPart("不客气")], 5)
    };
    var rendered = imagePolicyPlugin.BuildVisionMessages("stable", recordHistory, new ChatTurn("user", [new TextPart("再来")], 6), false);
    string Text(ChatMessageDescriptor message) => string.Concat(message.Segments.Select(segment => segment.Text));
    Check(rendered.Count == 6 && rendered.Where(message => message.Role == "assistant").All(message => !Text(message).Contains("程序记录"))
        && Text(rendered[2]) == "今天晴" && Text(rendered[4]) == "不客气",
        "Program records must not stay inside assistant messages.");
    Check(Text(rendered[3]).StartsWith("[程序记录：你上一条回复实际执行的工具调用") && Text(rendered[3]).Contains("imagegen 工具已生成并单独发送了一张图片")
        && Text(rendered[3]).Contains("[李四/654321] 谢谢") && Text(rendered[5]).StartsWith("[程序记录：你上一条回复") && Text(rendered[5]).Contains("再来"),
        "Program records must lead the following user message.");
    var echoed = ToolCallRecord.Prefix + "get_message（id=1）→ Message: [张三/123456] [图片] Attachment: [file_id: x]][chat+reply]\n破案了\n" +
        ImagePart.GeneratedRecord("a cute bird");
    Check(ToolCallRecord.StripEchoes(echoed) == "[chat+reply]\n破案了", "Echoed program records must be removed from replies.");
    Check(ToolCallRecord.StripEchoes("正常回复 [不相关]") == "正常回复 [不相关]" && ToolCallRecord.StripEchoes("前文\n[程序记录：没闭合\n后文") == "前文\n\n后文",
        "Only program records are removed; unclosed ones end at the line break.");
    Console.WriteLine("PASS: program records move to user messages and echoed records are stripped");
    {
        var bili = new QIncomingLightApp("com.tencent.miniapp_01", """{"app":"com.tencent.miniapp_01","prompt":"[QQ小程序]张三的视频","meta":{"detail_1":{"title":"哔哩哔哩","desc":"张三的 [测试] 视频\n第二行","qqdocurl":"https://b23.tv/abc123","preview":"x"}}}""");
        var news = new QIncomingLightApp("com.tencent.structmsg", """{"app":"com.tencent.structmsg","meta":{"news":{"title":"示例文章","desc":"一段简介","jumpUrl":"https://example.com/a","tag":"知乎"}}}""");
        Check(ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(bili) == "[小程序卡片 哔哩哔哩: 张三的 ［测试］ 视频 第二行 https://b23.tv/abc123]"
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(bili, brief: true) == "[小程序卡片 哔哩哔哩: 张三的 ［测试］ 视频 第二行]"
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(news) == "[小程序卡片 知乎: 示例文章 - 一段简介 https://example.com/a]"
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(new QIncomingLightApp("x", "not json")) == "[小程序卡片 x]"
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(new QIncomingLightApp("x", """{"meta":{"news":{"title":"t","jumpUrl":"javascript:alert(1)"}}}""")) == "[小程序卡片 x: t]"
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(new QIncomingLightApp("x", "{\"meta\":{\"news\":{\"title\":\"" + new string('长', 1000) + "\"}}}")).Length < 320
            && ShiroBot.AiChatPlugin.Resources.QqCardText.Describe(new QIncomingXml(1, """<?xml version="1.0"?><msg brief="[分享]示例" url="https://example.com/x"><item><title>示例标题</title><summary>示例摘要</summary></item><source name="示例来源"/></msg>""")) == "[XML卡片 示例来源: 示例标题 - 示例摘要 https://example.com/x]",
            "QQ share cards must expose source, title, description and web link, bounded and with unsafe links dropped.");
    }
    Check(UpstreamRefusal.Is("The prompt could not be submitted. The prompt contains sensitive words that violate Google's Generative AI Prohibited Use policy https://policies.google.com/terms/generative-ai/use-policy.")
        && !UpstreamRefusal.Is("今天晴") && !UpstreamRefusal.Is("我们聊聊 prompt 能不能提交"),
        "Upstream moderation refusals must be detected and ordinary replies left alone.");
    Console.WriteLine("PASS: upstream refusal text is detected");

    var loopMessages = new List<OpenAiMessage>
    {
        new() { Role = "system", Content = "stable" },
        new() { Role = "user", Content = new ChatMessageDescriptor { Role = "user", Segments = [new ContentSegment { Kind = SegmentKind.Text, Text = "看看那张图" }] } },
        new() { Role = "assistant", Content = "", ToolCalls = [new OpenAiToolCall { Id = "c1", Function = new() { Name = "get_message", Arguments = "{}" } }] },
        new() { Role = "tool", ToolCallId = "c1", Content = "ok" }
    };
    ChatToolRegistry.AppendAttachments(loopMessages, [new OpenAiMessage { Role = "user", Content = new ChatMessageDescriptor { Role = "user", Segments = [
        new ContentSegment { Kind = SegmentKind.Text, Text = "[工具读取的图片]" }, new ContentSegment { Kind = SegmentKind.Image, ImageFilePath = "/tmp/x.png", Mime = "image/png" }] } }]);
    Check(loopMessages.Count == 4 && loopMessages[^1].Role == "tool" && loopMessages[1].Content is ChatMessageDescriptor { HasImage: true, Segments.Count: 3 },
        "Tool-loaded images must be appended to the current user message instead of a new trailing user message.");
    var noUser = new List<OpenAiMessage> { new() { Role = "system", Content = "timer" } };
    ChatToolRegistry.AppendAttachments(noUser, [new OpenAiMessage { Role = "user", Content = "img" }]);
    Check(noUser.Count == 2, "Without a user message the attachment is still sent.");
    Console.WriteLine("PASS: tool-loaded images join the current user message");
}
await CacheStabilityChecks.RunAsync();
await MultipleFallbackChecks.RunAsync();
await TavilyKeyChecks.RunAsync();
await ToolExecutionChecks.RunAsync();
await ConcurrentTurnChecks.RunAsync();
await McpLeaseChecks.RunAsync();
await NudgeReplyChecks.RunAsync();
await RichReplyChecks.RunAsync();
await ReplyModeChecks.RunAsync();
await MemoryNotebookChecks.RunAsync();
await TimerRepeatChecks.RunAsync();
await TimerLimitChecks.RunAsync();
await TimerUpdateChecks.RunAsync();
ProactiveChecks.Run();
await ProactiveJudgeChecks.RunAsync();
await ProactiveChecks.RunHistoryAsync();
await McpChecks.RunAsync();
await RecallChecks.RunAsync();
await FetchTimerChecks.RunAsync();
await ToolLogChecks.RunAsync();
await ModelApiChecks.RunAsync();
await ImageGenerationChecks.RunAsync();
await ImageResponseMemoryChecks.RunAsync();
await ImageEditQuoteChecks.RunAsync();
await IdentityScopeChecks.RunAsync();

await PluginFilesChecks.RoundTripAndIsolationAsync();

// Plugin tools: discovered through the ChatTools contract, called with the model's arguments and the conversation,
// after-reply actions kept for after the text reply.
{
    var services = new FakePluginServices();
    services.Add("chat.tool.send_meme", "MemePlugin",
        new ChatToolInfo("Send a meme.", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } } },
            "Use memes sparingly."),
        request =>
        {
            services.LastCall = ShiroBot.SDK.Plugin.PluginJson.Deserialize<ChatToolCall>(request);
            return ShiroBot.SDK.Plugin.PluginJson.Serialize(new ChatToolResult("selected", new ChatAfterReply("send_meme", new JsonObject { ["id"] = "m1" })));
        });
    services.Add("chat.tool.web_fetch", "Other", new ChatToolInfo("Clashes with a built-in."), _ => []);
    services.Add("chat.tool.bad name", "Other", new ChatToolInfo("Invalid name."), _ => []);
    services.Add("chat.tool.no_description", "Other", new ChatToolInfo(""), _ => []);
    var toolBot = DispatchProxy.Create<IBotContext, TestProxy>();
    ((TestProxy)(object)toolBot).Call = (method, _) => method.Name == "get_Services" ? services : throw new NotSupportedException(method.Name);
    var chat = new ChatToolContext("qq", "test", "Group", "g1", "m1", "u1", true, false);

    PluginToolEntry selectedTool = new() { ProviderId = "MemePlugin", Service = "chat.tool.send_meme", Name = "send_meme", AdminOnly = false,
        Prompt = "Use memes sparingly." };
    var tools = PluginChatTool.Discover(toolBot, chat, new HashSet<string> { "web_fetch" }, [selectedTool]);
    Check(tools is [{ Definition.Function.Name: "send_meme", SystemPrompt: "Use memes sparingly.", MaxCallsPerTurn: int.MaxValue }],
        "Plugin tools must skip clashing, invalid and undescribed tools.");
    Check(tools[0].Definition.Function.Description == "[MemePlugin] Send a meme.", "Plugin tool descriptions name their provider.");
    Check(PluginChatTool.Discover(toolBot, chat, new HashSet<string>(), [selectedTool], disabled: ["SEND_MEME"]).All(tool => tool.Definition.Function.Name != "send_meme"),
        "Disabled plugin tools must not be offered.");
    var result = await tools[0].ExecuteAsync("""{"query":"猫"}""");
    Check(result == "selected" && services.LastCall is { Context.ChannelId: "g1", Context.IsGroup: true } &&
          (string?)services.LastCall.Arguments["query"] == "猫",
        "Plugin tools must pass the model's arguments and the conversation context.");
    Check(tools[0].FollowUps is [{ Name: "send_meme" } followUp] && (string?)followUp.Arguments?["id"] == "m1",
        "Plugin tools must keep after-reply actions.");
    var saveRequest = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "save-request",
        Channel = Channel.Group("g1"), Sender = new User("u1"), Timestamp = DateTimeOffset.UtcNow, Segments = [] };
    var priorImage = saveRequest with { MessageId = "image", Timestamp = saveRequest.Timestamp.AddSeconds(-10),
        Segments = [new ImageSegment("https://example.invalid/image.png")] };
    Check(AiChatPlugin.RecentSaveImage(saveRequest, [priorImage]) == priorImage,
        "Separate save request resolves the same sender's recent image.");
    Check(AiChatPlugin.RecentSaveImage(saveRequest, [priorImage with { Sender = new User("other") },
        priorImage with { InstanceId = "other" }, priorImage with { Channel = Channel.Group("other") },
        priorImage with { Timestamp = saveRequest.Timestamp.AddMinutes(-3) }]) is null,
        "Recent save images exclude other senders, instances, channels and expired context.");
    var imageBytes = new byte[] { 1, 2, 3 };
    var imageArgs = new JsonObject { ["image_ids"] = new JsonArray(2) };
    var snapshots = await AiChatPlugin.ResolvePluginImagesAsync(imageArgs,
        [new ImagePart(null, "image/png", 1, [9]), new ImagePart(null, "image/png", 3, imageBytes)], 1, default);
    Check(snapshots.Count == 1 && snapshots[0].Id == 2 && Convert.FromBase64String(snapshots[0].Base64).SequenceEqual(imageBytes),
        "Plugin tools select exact historical image bytes instead of refetching a URL.");
    var current = await AiChatPlugin.ResolvePluginImagesAsync(new JsonObject(),
        [new ImagePart(null, "image/png", 1, [9]), new ImagePart(null, "image/png", 3, imageBytes)], 1, default);
    Check(current.Count == 1 && current[0].Id == 1, "Default plugin images include current/quoted attachments only.");
    try
    {
        await AiChatPlugin.ResolvePluginImagesAsync(new JsonObject { ["image_ids"] = new JsonArray(99) }, [], 0, default);
        throw new Exception("Invalid historical image IDs were accepted.");
    }
    catch (ArgumentException) { }
    tools[0].ResolveImages = (_, _) => Task.FromResult(snapshots);
    await tools[0].ExecuteAsync("{}");
    Check(services.LastCall?.Context.Images is [{ Id: 2, Base64: "AQID" }],
        "Image snapshots survive the real plugin tool JSON boundary.");
    services.Handlers.Clear();
    Check((await tools[0].ExecuteAsync("{}")).Contains("not available", StringComparison.Ordinal),
        "A provider that went away must turn into a text reply.");
    Console.WriteLine("PASS: plugin tool discovery, calls, after-reply actions and unavailable providers");
}

sealed class FakePluginServices : IPluginServices
{
    public Dictionary<string, (string Provider, byte[] Metadata)> Infos { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Func<byte[], byte[]>> Handlers { get; } = new(StringComparer.Ordinal);
    public ChatToolCall? LastCall { get; set; }

    public void Add(string name, string provider, ChatToolInfo info, Func<byte[], byte[]> handler)
    {
        Infos[name] = (provider, ShiroBot.SDK.Plugin.PluginJson.Serialize(info));
        Handlers[name] = handler;
    }

    public IReadOnlyList<PluginServiceInfo> Find(string prefix) =>
    [
        .. Infos.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new PluginServiceInfo(pair.Key, pair.Value.Provider, null) { MetadataUtf8 = pair.Value.Metadata })
    ];

    public Task<ReadOnlyMemory<byte>> CallUtf8Async(string name, ReadOnlyMemory<byte> request, CancellationToken cancellationToken = default) =>
        Handlers.TryGetValue(name, out var handler)
            ? Task.FromResult<ReadOnlyMemory<byte>>(handler(request.ToArray()))
            : throw new PluginServiceUnavailableException(name);
}

sealed class StubHandler : HttpMessageHandler
{
    public List<JsonElement> Requests { get; } = [];
    public string RespondInitial { get; }
    public Func<JsonElement, string> Respond { get; set; }
    public Func<JsonElement, HttpStatusCode> Status { get; set; } = _ => HttpStatusCode.OK;
    public StubHandler(Func<JsonElement, string> respond)
    {
        Respond = respond;
        using var doc = JsonDocument.Parse("{\"model\":\"primary\"}");
        RespondInitial = respond(doc.RootElement);
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Requests.Add(doc.RootElement.Clone());
        return new HttpResponseMessage(Status(doc.RootElement)) { Content = new StringContent(Respond(doc.RootElement), Encoding.UTF8, "application/json") };
    }
}
sealed class FakeTool(string name) : IChatTool
{
    public int Calls { get; private set; }
    public string? LastArguments { get; private set; }
    public OpenAiTool Definition => new() { Function = new() { Name = name, Description = name, Parameters = new { type = "object" } } };
    public string SystemPrompt => name;
    public int MaxCallsPerTurn => 1;
    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default) { Calls++; LastArguments = arguments; return Task.FromResult(name + " result"); }
    public void Dispose() { }
}
public class TestProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Call { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!, args);
}
sealed class BigTool(string name, int chars, Func<int> onCall) : IChatTool
{
    public OpenAiTool Definition => new() { Function = new() { Name = name, Description = name, Parameters = new { type = "object" } } };
    public string SystemPrompt => name;
    public int MaxCallsPerTurn => int.MaxValue;
    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        var step = onCall();
        return Task.FromResult($"{name} 第{step}步 " + new string('页', chars));
    }
    public void Dispose() { }
}
