using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Dashboard;
using ShiroBot.SDK.Plugin;

internal static class PluginServiceChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static readonly ChatToolContext Chat = new("qq", "test", "Group", "g", "m", "alice", true, false, TurnId: new string('a', 32));
    private static PluginToolEntry Entry(string provider = "Weather", string service = "weather.query", string name = "weather") =>
        new() { ProviderId = provider, Service = service, Name = name, AdminOnly = false };
    private static IBotContext Bot(FakePluginServices services, bool admin = false)
    {
        var bot = DispatchProxy.Create<IBotContext, TestProxy>();
        ((TestProxy)(object)bot).Call = (method, _) => method.Name switch { "get_Services" => services, "IsAdmin" => admin, _ => throw new NotSupportedException(method.Name) };
        return bot;
    }
    private static void Add(FakePluginServices services, string name, string provider, Func<byte[], byte[]> handler, string protocol = "json")
    {
        services.Add(name, provider, new ChatToolInfo("Weather query", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject {
            ["city"] = new JsonObject { ["type"] = "string" } } }), handler);
        var meta = JsonNode.Parse(services.Infos[name].Metadata)!.AsObject(); meta["protocol"] = protocol;
        services.Infos[name] = (provider, Encoding.UTF8.GetBytes(meta.ToJsonString()));
    }

    public static async Task RunAsync()
    {
        await ExplicitRegistrationAndOverridesAsync();
        await ProviderChangesAndRevocationAsync();
        await ContextAndLegacyAdaptersAsync();
        await DashboardRegistrationPersistenceAsync();
        await BatchRegistrationAtomicAsync();
        await UnlimitedPluginRoundsAsync();
    }

    private static async Task ExplicitRegistrationAndOverridesAsync()
    {
        var services = new FakePluginServices(); JsonNode? received = null;
        Add(services, "weather.query", "Weather", bytes => { received = JsonNode.Parse(bytes); return "{\"temperature\":18}"u8.ToArray(); });
        Add(services, "weather.delete", "Weather", _ => throw new Exception("Unselected interface executed"));
        var bot = Bot(services);
        Check(PluginChatTool.Discover(bot, Chat, new HashSet<string>(), []).Count == 0, "Empty registration automatically exposed services.");
        var entry = Entry(); entry.Description = "Local weather"; entry.Prompt = "Use city names.";
        entry.Parameters = "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\",\"enum\":[\"Shanghai\"]}},\"required\":[\"city\"]}";
        using var tool = PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [entry]).Single();
        Check(tool.Definition.Function.Name == "weather" && tool.Definition.Function.Description == "[Weather] Local weather" && tool.SystemPrompt == "Use city names." &&
            tool.MaxCallsPerTurn == int.MaxValue && JsonSerializer.Serialize(tool.Definition.Function.Parameters).Contains("Shanghai"), "Administrator tool overrides or unlimited calls were ignored.");
        Check(await tool.ExecuteAsync("{\"city\":\"Shanghai\"}") == "{\"temperature\":18}" && received!.AsObject().Count == 1 &&
            received["city"]!.GetValue<string>() == "Shanghai", "Ordinary JSON interface received a chat envelope or lost its result.");
        Check(PluginChatTool.Discover(bot, Chat, new HashSet<string> { "weather" }, [entry]).Count == 0, "Built-in name collision was exposed.");
        entry.Enabled = false;
        Check(PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [entry]).Count == 0, "Disabled registration exposed.");
        entry.Enabled = true; entry.AdminOnly = true;
        Check(PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [entry]).Count == 0 &&
            PluginChatTool.Discover(Bot(services, true), Chat, new HashSet<string>(), [entry]).Count == 1, "Administrator-only scope was not enforced.");
        entry.AdminOnly = false;
        Check(PluginChatTool.Discover(bot, Chat with { Proactive = true }, new HashSet<string>(), [entry]).Count == 0, "Proactive permission was inferred.");
        entry.AllowProactive = true;
        Check(PluginChatTool.Discover(bot, Chat with { Proactive = true }, new HashSet<string>(), [entry]).Count == 1, "Explicit proactive permission ignored.");
        Console.WriteLine("PASS: ExplicitRegistrationAndOverridesAsync (default empty, new services stay off, JSON invocation, schema/name/prompt, unlimited calls, disable/collisions/scopes)");
    }

    private static async Task ProviderChangesAndRevocationAsync()
    {
        var services = new FakePluginServices(); var calls = 0; var enabled = true;
        Add(services, "weather.query", "Weather", _ => { calls++; return "{}"u8.ToArray(); });
        var bot = Bot(services); var entry = Entry();
        using var tool = PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [entry], isRegistered: _ => enabled).Single();
        services.Infos["weather.query"] = ("OtherPlugin", services.Infos["weather.query"].Metadata);
        Check((await tool.ExecuteAsync("{}")).Contains("not available") && calls == 0 &&
            PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [entry]).Count == 0, "Same-name replacement received another provider's registration.");
        services.Infos["weather.query"] = ("Weather", services.Infos["weather.query"].Metadata);
        enabled = false;
        Check((await tool.ExecuteAsync("{}")).Contains("no longer enabled") && calls == 0, "Removed registration remained callable in an existing turn.");
        enabled = true; services.Infos.Remove("weather.query");
        Check((await tool.ExecuteAsync("{}")).Contains("not available") && calls == 0, "Unloaded provider called.");
        Console.WriteLine("PASS: ProviderChangesAndRevocationAsync (provider identity, unload and removal after tool discovery)");
    }

    private static async Task ContextAndLegacyAdaptersAsync()
    {
        var services = new FakePluginServices(); JsonNode? received = null;
        Add(services, "sandbox.run", "Sandbox", bytes => { received = JsonNode.Parse(bytes); return ShiroBot.SDK.Plugin.PluginJson.Serialize(new ChatToolResult("context-ok")); }, "context-v1");
        var bot = Bot(services);
        using var tool = PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [Entry("Sandbox", "sandbox.run", "sandbox")]).Single();
        Check(await tool.ExecuteAsync("{\"context\":{\"sender_id\":\"mallory\",\"task_id\":\"bad\"}}") == "context-ok" &&
            received!["context"]!["sender_id"]!.GetValue<string>() == "alice" && received["context"]!["task_id"]!.GetValue<string>() == Chat.TurnId &&
            received["arguments"]!["context"]!["sender_id"]!.GetValue<string>() == "mallory", "Model arguments replaced trusted service context.");
        services.Add("chat.tool.legacy", "Legacy", new ChatToolInfo("Legacy"), bytes => {
            var call = ShiroBot.SDK.Plugin.PluginJson.Deserialize<ChatToolCall>(bytes)!;
            Check(call.Context.TurnId == Chat.TurnId && call.Context.SenderId == "alice", "Legacy context changed.");
            return ShiroBot.SDK.Plugin.PluginJson.Serialize(new ChatToolResult("legacy-ok", new ChatAfterReply("deliver"))); });
        using var legacy = PluginChatTool.Discover(bot, Chat, new HashSet<string>(), [Entry("Legacy", "chat.tool.legacy", "legacy")]).Single();
        Check(await legacy.ExecuteAsync("{}") == "legacy-ok" && legacy.FollowUps.Single().Name == "deliver", "Explicit legacy adapter lost follow-up actions.");
        Console.WriteLine("PASS: ContextAndLegacyAdaptersAsync (trusted context-v1 task identity and explicitly registered legacy services)");
    }

    private static async Task DashboardRegistrationPersistenceAsync()
    {
        var services = new FakePluginServices(); Add(services, "weather.query", "Weather", _ => "{}"u8.ToArray());
        var settings = new PluginConfig(); settings.Default.Model = "keep-model";
        var patchCalls = new List<(string Key, object Value)>();
        var config = DispatchProxy.Create<IConfigContext, TestProxy>();
        ((TestProxy)(object)config).Call = (method, args) => {
            if (method.Name == "Load") return settings;
            if (method.Name == "SetValue") { patchCalls.Add(((string)args![0]!, args[1]!)); return null; }
            throw new Exception("Unexpected config write: " + method.Name);
        };
        var bot = Bot(services);
        ((TestProxy)(object)bot).Call = (method, _) => method.Name switch { "get_Services" => services, "get_Config" => config, _ => throw new NotSupportedException(method.Name) };
        var plugin = new AiChatPlugin();
        typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, bot);
        typeof(AiChatPlugin).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, settings);
        var render = typeof(AiChatPlugin).GetMethod("RenderPluginToolsPageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var page = new DashboardContext("plugin-tools", new Dictionary<string, string>());
        var ui = (UiLayout)await (Task<UiNode>)render.Invoke(plugin, [page, CancellationToken.None])!;
        var available = ui.Children.OfType<UiLayout>().SelectMany(card => card.Children).OfType<UiCollection>().Single(table => table.Actions.Any(action => action.Id == "register"));
        Check(ui.Children.OfType<UiForm>().All(form => form.Dialog), "Adding a tool still requires an inline form.");
        var serviceKey = available.Rows().Single().Key;
        var result = await available.Invoke("register", serviceKey, new DashboardEvent(page, "register"), default)!;
        Check(result.Ok && result.Refresh && result.OpenFormId is null && settings.ToolUse.PluginTools.Entries is [{ ProviderId: "Weather", Service: "weather.query", Name: "weather_query", Enabled: true, AdminOnly: true, AllowProactive: false, Description: "", Parameters: "", Prompt: "" }] &&
            patchCalls.Count == 1 && patchCalls[0].Key == "tool_use.plugin_tools.entries" && settings.Default.Model == "keep-model", "Dashboard failed to register or overwrote unrelated config.");
        var duplicate = await available.Invoke("register", serviceKey, new DashboardEvent(page, "register"), default)!;
        Check(!duplicate.Ok && patchCalls.Count == 1, "Duplicate interface was persisted.");
        ui = (UiLayout)await (Task<UiNode>)render.Invoke(plugin, [page, CancellationToken.None])!;
        var connected = ui.Children.OfType<UiLayout>().SelectMany(card => card.Children).OfType<UiCollection>().Single(table => table.Actions.Any(action => action.Id == "customize"));
        var customize = await connected.Invoke("customize", serviceKey, new DashboardEvent(page, "customize"), default)!;
        var edit = ui.Children.OfType<UiForm>().Single(item => item.Id == customize.OpenFormId);
        Check(edit.Dialog && edit.Fields.All(field => field.Key != "max_calls") && connected.Rows().Single().Cells[0] == "weather_query", "Customization is not optional or still exposes a call limit.");
        var edited = new DashboardForm(new JsonObject { ["name"] = "weather_local", ["enabled"] = false,
            ["admin_only"] = true, ["allow_proactive"] = true, ["description"] = "Override weather", ["prompt"] = "Ask for the city.",
            ["parameters"] = "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}},\"required\":[\"city\"]}" });
        var saved = await edit.Invoke(edited, new DashboardEvent(page, edit.Id), default);
        Check(saved.Ok && settings.ToolUse.PluginTools.Entries is [{ Name: "weather_local", Enabled: false, AdminOnly: true,
            AllowProactive: true, Description: "Override weather", Prompt: "Ask for the city." }] &&
            settings.ToolUse.PluginTools.Entries[0].Parameters.Contains("required") && patchCalls.Count == 2 && settings.Default.Model == "keep-model", "Dashboard edit did not persist the overrides and scopes.");
        Check(!(await edit.Invoke(edited, new DashboardEvent(page, edit.Id), default)).Ok && patchCalls.Count == 2, "Stale edit overwrote renamed registration.");
        ui = (UiLayout)await (Task<UiNode>)render.Invoke(plugin, [page, CancellationToken.None])!;
        connected = ui.Children.OfType<UiLayout>().SelectMany(card => card.Children).OfType<UiCollection>().Single(table => table.Actions.Any(action => action.Id == "customize"));
        Check((await connected.Invoke("remove", serviceKey, new DashboardEvent(page, "remove"), default)!).Ok, "Remove action failed.");
        Check(settings.ToolUse.PluginTools.Entries.Count == 0 && patchCalls.Count == 3 && patchCalls.All(call => call.Key == "tool_use.plugin_tools.entries"), "Removal did not persist a targeted empty registration list.");
        await available.Invoke("register", serviceKey, new DashboardEvent(page, "register"), default)!;
        Add(services, "weather_query", "OtherWeather", _ => "{}"u8.ToArray());
        ui = (UiLayout)await (Task<UiNode>)render.Invoke(plugin, [page, CancellationToken.None])!;
        available = ui.Children.OfType<UiLayout>().SelectMany(card => card.Children).OfType<UiCollection>().Single(table => table.Actions.Any(action => action.Id == "register"));
        Check(available.Rows().Count == 1, "Already connected service still appears as available.");
        Check((await available.Invoke("register", available.Rows().Single().Key, new DashboardEvent(page, "register"), default)!).Ok &&
            settings.ToolUse.PluginTools.Entries.Select(entry => entry.Name).SequenceEqual(new[] { "weather_query", "weather_query_2" }), "One-click registration failed to choose a unique default name.");
        Check(patchCalls.SelectMany(call => (Dictionary<string, object>[])call.Value).All(entry => !entry.ContainsKey("max_calls_per_turn")), "Obsolete call limit still persisted.");
        Console.WriteLine("PASS: DashboardRegistrationPersistenceAsync (one-click add, unique defaults, optional customization dialog, no call-limit field, targeted edits/removal, duplicate/stale rejection)");
    }

    private static async Task BatchRegistrationAtomicAsync()
    {
        var services = new FakePluginServices();
        Add(services, "batch.run", "First", _ => "{}"u8.ToArray());
        Add(services, "batch_run", "Second", _ => "{}"u8.ToArray());
        Add(services, "batch.extra", "Unselected", _ => "{}"u8.ToArray());
        Add(services, "batch.bad", "BadSchema", _ => "{}"u8.ToArray());
        var metadata = JsonNode.Parse(services.Infos["batch.bad"].Metadata)!.AsObject();
        metadata["parameters"] = new JsonObject { ["type"] = "array" };
        services.Infos["batch.bad"] = ("BadSchema", Encoding.UTF8.GetBytes(metadata.ToJsonString()));
        var settings = new PluginConfig(); settings.Default.Model = "keep-model";
        var keep = Entry("Existing", "keep.service", "custom_keep"); keep.Prompt = "Keep all overrides"; keep.Enabled = false;
        settings.ToolUse.PluginTools.Entries.Add(keep);
        var patches = new List<string>();
        var config = DispatchProxy.Create<IConfigContext, TestProxy>();
        ((TestProxy)(object)config).Call = (method, args) => {
            if (method.Name == "Load") return settings;
            if (method.Name == "SetValue") { patches.Add((string)args![0]!); return null; }
            throw new NotSupportedException(method.Name);
        };
        var bot = Bot(services);
        ((TestProxy)(object)bot).Call = (method, _) => method.Name switch { "get_Services" => services, "get_Config" => config, _ => throw new NotSupportedException(method.Name) };
        var plugin = new AiChatPlugin();
        typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, bot);
        typeof(AiChatPlugin).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, settings);
        var page = new DashboardContext("plugin-tools", new Dictionary<string, string>());
        var render = typeof(AiChatPlugin).GetMethod("RenderPluginToolsPageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ui = (UiLayout)await (Task<UiNode>)render.Invoke(plugin, [page, CancellationToken.None])!;
        var form = ui.Children.OfType<UiForm>().Single(item => item.Id == "batch-register-tools");
        Check(form.Dialog && form.Fields is [{ Kind: UiFieldKind.MultiSelect, Key: "services" }], "Batch registration requires configuration beyond selecting services.");
        string Key(string label) => form.Fields.Single().Options.Single(option => option.Label == label).Value;
        Task<DashboardResult> Submit(params string[] keys) => form.Invoke(new DashboardForm(new JsonObject {
            ["services"] = new JsonArray(keys.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()) }), new DashboardEvent(page, form.Id), default);
        Check(!(await Submit()).Ok && !(await Submit(Key("First / batch.run"), "unavailable")).Ok && patches.Count == 0 && settings.ToolUse.PluginTools.Entries.SequenceEqual(new[] { keep }), "Invalid batch partially persisted or accepted an empty selection.");
        Check(!(await Submit(Key("First / batch.run"), Key("BadSchema / batch.bad"))).Ok && patches.Count == 0, "Invalid schema left a partially registered batch.");
        Check((await Submit(Key("First / batch.run"), Key("Second / batch_run"), Key("First / batch.run"))).Ok && patches.SequenceEqual(new[] { "tool_use.plugin_tools.entries" }), "Batch was not deduplicated and persisted atomically.");
        var entries = settings.ToolUse.PluginTools.Entries;
        Check(entries.Select(entry => entry.Name).SequenceEqual(new[] { "custom_keep", "batch_run", "batch_run_2" }) &&
            entries[0] == keep && entries[0].Prompt == "Keep all overrides" && !entries[0].Enabled && entries.Skip(1).All(entry => entry.Enabled && entry.AdminOnly && !entry.AllowProactive && entry.Parameters == "") &&
            entries.All(entry => entry.ProviderId != "Unselected") && settings.Default.Model == "keep-model", "Batch changed existing entries/unselected services or lost defaults/name collision handling.");
        Check(!(await Submit(Key("First / batch.run"), Key("Second / batch_run"))).Ok && patches.Count == 1 && entries.Count == 3, "Stale batch duplicated registrations or wrote again.");
        Console.WriteLine("PASS: BatchRegistrationAtomicAsync (selection-only dialog, unique defaults, deduplication, one targeted write, invalid/stale/schema failure atomicity, existing/unselected entries preserved)");
    }

    private static async Task UnlimitedPluginRoundsAsync()
    {
        var services = new FakePluginServices(); var calls = 0;
        Add(services, "weather.query", "Weather", _ => { calls++; return "{}"u8.ToArray(); });
        using var tool = PluginChatTool.Discover(Bot(services), Chat, new HashSet<string>(), [Entry()]).Single();
        static string Completion(string text) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = text } } } });
        static string ToolCall(int index, bool progress = false) => JsonSerializer.Serialize(new { choices = new[] { new { message = new {
            role = "assistant", content = "", tool_calls = (progress ? new[] { "weather", "send_message" } : new[] { "weather" }).Select(name => new {
                id = name + index, type = "function", function = new { name, arguments = "{}" } }).ToArray() } } } });
        var handler = new StubHandler(_ => Completion("done"));
        handler.Respond = _ => handler.Requests.Count <= 35 ? ToolCall(handler.Requests.Count, handler.Requests.Count == 1) : Completion("done");
        using var client = new OpenAiClient(10, "");
        var clients = (Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
        clients["https://example.invalid/v1"] = new HttpClient(handler);
        using var registry = new ChatToolRegistry { ContextOptions = new ToolContextOptions(LongTaskMaxRounds: 2) };
        registry.Register(tool);
        var progress = new FakeTool("send_message"); registry.Register(progress);
        var model = new ModelEntry { Name = "test", BaseUrl = "https://example.invalid/v1", ApiKey = "test" };
        var answer = await registry.ChatAsync(client, model, [new OpenAiMessage { Content = "question" }], 0);
        Check(answer == "done" && calls == 35 && handler.Requests.Count == 36 && progress.Calls == 1 &&
            handler.Requests.All(request => !request.TryGetProperty("tool_choice", out var choice) || choice.GetString() != "none"), "Unlimited rounds stopped at a normal/long-task cap or disabled tools.");
        handler.Requests.Clear(); calls = 0;
        handler.Respond = _ => handler.Requests.Count == 1 ? ToolCall(1) : Completion("limited");
        Check(await registry.ChatAsync(client, model, [new OpenAiMessage { Content = "question" }], 1) == "limited" && calls == 1 &&
            handler.Requests[1].GetProperty("tool_choice").GetString() == "none", "Explicit finite round limit no longer works.");
        using var stop = new CancellationTokenSource(); handler.Requests.Clear(); calls = 0;
        Add(services, "weather.query", "Weather", _ => { if (++calls == 3) stop.Cancel(); return "{}"u8.ToArray(); });
        handler.Respond = _ => ToolCall(handler.Requests.Count);
        try { await registry.ChatAsync(client, model, [new OpenAiMessage { Content = "question" }], 0, ct: stop.Token); throw new Exception("Unlimited loop ignored cancellation."); }
        catch (OperationCanceledException) { Check(calls == 3 && handler.Requests.Count == 3, "Cancellation dispatched another model/tool call."); }
        Console.WriteLine("PASS: UnlimitedPluginRoundsAsync (35 plugin rounds, progress message preserves unlimited mode, explicit finite limits and cancellation)");
    }
}
