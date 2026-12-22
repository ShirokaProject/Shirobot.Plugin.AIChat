using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.Usage;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

internal static class ToolExecutionChecks
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static ModelEntry Model(string name, bool vision = true) => new() {
        Name = name, BaseUrl = "https://example.invalid/v1", ApiKey = "test", SupportsVision = vision
    };
    private static List<OpenAiMessage> Messages() => [
        new() { Role = "system", Content = "fixed persona" },
        new() { Role = "user", Content = "prior request" },
        new() { Role = "assistant", Content = "prior answer" },
        new() { Role = "user", Content = new ChatMessageDescriptor { Role = "user",
            Segments = [new() { Kind = SegmentKind.Text, Text = "current task" }] } }
    ];
    private static string Text(string text) => JsonSerializer.Serialize(new {
        choices = new[] { new { message = new { role = "assistant", content = text }, finish_reason = "stop" } }
    });
    private static string Call(string id, string name, string arguments = "{}", string reasoning = "") => JsonSerializer.Serialize(new {
        choices = new[] { new { message = new { role = "assistant", content = "", reasoning_content = reasoning,
            tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } }, finish_reason = "tool_calls" } }
    });
    private static string Delegate(string task = "do task") => Call("delegate-1", ToolExecutionTool.Name, JsonSerializer.Serialize(new { task }));
    private static OpenAiClient Client(Upstream handler)
    {
        var client = new OpenAiClient(10, "");
        ((Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", Flags)!.GetValue(client)!)["https://example.invalid/v1"] = new HttpClient(handler);
        return client;
    }
    private static string ModelOf(JsonElement request) => request.GetProperty("model").GetString()!;
    private static string[] ToolNames(JsonElement request) => request.GetProperty("tools").EnumerateArray()
        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
    private static string TranscriptText(JsonElement request) => string.Join("\n", request.GetProperty("messages").EnumerateArray().Select(message => {
        var content = message.GetProperty("content");
        return content.ValueKind == JsonValueKind.String ? content.GetString() : content.ValueKind == JsonValueKind.Array
            ? string.Concat(content.EnumerateArray().Where(part => part.TryGetProperty("text", out _)).Select(part => part.GetProperty("text").GetString())) : "";
    }));
    private static void PrefixUnchanged(JsonElement earlier, JsonElement later)
    {
        Check(earlier.GetProperty("tools").GetRawText() == later.GetProperty("tools").GetRawText(), "Tool schemas changed between steps.");
        var before = earlier.GetProperty("messages");
        var after = later.GetProperty("messages");
        Check(after.GetArrayLength() >= before.GetArrayLength(), "Sent messages were removed.");
        for (var i = 0; i < before.GetArrayLength(); i++)
            Check(before[i].GetRawText() == after[i].GetRawText(), $"Already-sent message {i} changed during handoff.");
    }

    internal static async Task RunAsync()
    {
        await UnconfiguredExecutionUsesOriginalPathAsync();
        await DelegationAndStablePrefixesAsync();
        await DelegatedCompactionIsolationAsync();
        await DelegatedAttachmentsAndPermissionsAsync();
        await DelegatedRetryAndCancellationAsync();
        await ConfiguredChatAndHistoryAsync();
    }

    internal static async Task UnconfiguredExecutionUsesOriginalPathAsync()
    {
        var config = new PluginConfig();
        var plugin = new AiChatPlugin();
        typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, config);
        var resolve = typeof(AiChatPlugin).GetMethod("ResolveExecutionModel", Flags)!;
        Check(config.ToolUse.ExecutionModel == "" && resolve.Invoke(plugin, null) is null, "Executor must default to the original path.");
        config.ToolUse.ExecutionModel = "  ";
        Check(resolve.Invoke(plugin, null) is null, "Whitespace must retain the original path.");
        config.ToolUse.ExecutionModel = "provider-worker";
        config.Models = [new() { Name = "worker", Provider = "provider" }];
        Check(ReferenceEquals(resolve.Invoke(plugin, null), config.Models[0]), "Provider-qualified executor resolution failed.");
        config.ToolUse.ExecutionModel = "missing";
        try { resolve.Invoke(plugin, null); throw new Exception("Missing executor silently used the main model."); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        config.ToolUse.Enabled = false;
        Check(resolve.Invoke(plugin, null) is null, "Disabled tools must not resolve the executor.");

        var requests = new List<List<JsonElement>>();
        foreach (var explicitNull in new[] { false, true })
        {
            using var upstream = new Upstream((_, step, _) => Task.FromResult(step == 1 ? Call("t", "read") : Text("main answer")));
            using var client = Client(upstream);
            using var registry = new ChatToolRegistry();
            var tool = new ReadProbe("read"); registry.Register(tool);
            var messages = Messages();
            var reply = explicitNull
                ? await registry.ChatAsync(client, Model("main"), messages, 3, executionModel: null)
                : await registry.ChatAsync(client, Model("main"), messages, 3);
            Check(reply == "main answer" && tool.Calls == 1 && upstream.Requests.All(r => ModelOf(r) == "main"), "Original direct execution changed.");
            Check(ToolNames(upstream.Requests[0]).SequenceEqual(["read"]) &&
                upstream.Requests[0].GetProperty("messages")[0].GetProperty("content").GetString() == "fixed persona", "Original schema/system changed.");
            requests.Add(upstream.Requests);
        }
        Check(requests[0].Select(r => r.GetRawText()).SequenceEqual(requests[1].Select(r => r.GetRawText())), "Explicitly unset executor changed serialized requests.");
        Console.WriteLine("PASS: UnconfiguredExecutionUsesOriginalPathAsync");
    }

    internal static async Task DelegationAndStablePrefixesAsync()
    {
        using var upstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
            ? step == 1 ? Delegate() : Text("主模型最终回答：42")
            : step switch { 1 => Call("read-1", "read", reasoning: "WORKER_PRIVATE_REASONING"),
                2 => Call("write-1", "write"), _ => Text("查询得出 42，文件已准备。") }));
        using var client = Client(upstream);
        using var registry = new ChatToolRegistry();
        var read = new ReadProbe("read") { Result = "RAW_EXECUTOR_ONLY\n" + new string('x', 10000) };
        var write = new Probe("write"); registry.Register(write); registry.Register(read);
        var messages = Messages();
        var originalUser = (ChatMessageDescriptor)messages[^1].Content;
        var trace = new List<OpenAiMessage>();
        var visible = new List<string>();
        var reply = await registry.ChatAsync(client, Model("main"), messages, 0, text => { visible.Add(text); return Task.CompletedTask; },
            verifyFinal: (text, called) => {
                if (text.StartsWith("主模型")) Check(called.Contains("read") && called.Contains("write"), "Final claim checks lost delegated tool names.");
                return null;
            }, executionModel: Model("worker"), executionTranscript: trace);
        Check(reply == "主模型最终回答：42" && read.Calls == 1 && write.Calls == 1, "Delegation failed or main did not produce the final reply.");
        Check(upstream.Requests.Select(ModelOf).SequenceEqual(["main", "worker", "worker", "worker", "main"]), "Unexpected model route.");
        var parent = upstream.Requests.Where(r => ModelOf(r) == "main").ToArray();
        var child = upstream.Requests.Where(r => ModelOf(r) == "worker").ToArray();
        Check(parent.All(r => ToolNames(r).SequenceEqual([ToolExecutionTool.Name])) &&
            child.All(r => ToolNames(r).SequenceEqual(["read", "write"])), "Parent/child schemas leaked or allowed recursion.");
        PrefixUnchanged(parent[0], parent[1]); PrefixUnchanged(child[0], child[1]); PrefixUnchanged(child[1], child[2]);
        Check(!parent[1].GetRawText().Contains("RAW_EXECUTOR_ONLY\\n" + new string('x', 1000)) &&
            !parent[1].GetRawText().Contains("WORKER_PRIVATE_REASONING"), "Raw transcript or private reasoning reached the main model.");
        Check(child[1].GetRawText().Contains("WORKER_PRIVATE_REASONING"), "Executor lost its own reasoning.");
        Check(originalUser.Segments.Count == 1 && visible.All(text => !text.Contains("查询得出")), "Executor modified the shared user descriptor or streamed its private handoff.");
        var record = ToolCallRecord.Describe(trace, new HashSet<string> { "read" });
        Check(record.Contains("read（") && record.Contains("write（") && !record.Contains("delegate_tools（"), "Actual tools were lost from persisted evidence.");
        Console.WriteLine("PASS: DelegationAndStablePrefixesAsync");
    }

    internal static async Task DelegatedAttachmentsAndPermissionsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-execution-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new DownloadedFiles(() => root);
            var file = await files.SaveAsync(Encoding.UTF8.GetBytes("sum\n42\n"), "text/csv", "answer.csv", default);
            var image = new OpenAiMessage { Role = "user", Content = new ChatMessageDescriptor { Role = "user", Segments = [
                new() { Kind = SegmentKind.Text, Text = "tool-image" },
                new() { Kind = SegmentKind.Image, InlineBytes = [137, 80, 78, 71], Mime = "image/png" }
            ] } };
            using var upstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
                ? step == 1 ? Delegate() : Text("主模型看图并回答")
                : step switch { 1 => Call("deny-1", "blocked"), 2 => Call("read-1", "read"), _ => Text("文件已准备") }));
            using var client = Client(upstream);
            using var registry = new ChatToolRegistry();
            var read = new ReadProbe("read") { Images = [image], Result = file.file_id };
            var blocked = new Probe("blocked");
            var context = new IChatTool[] { RefusedChatTool.Wrap(blocked, "not authorized")!, read };
            var messages = Messages();
            ((ChatMessageDescriptor)messages[^1].Content).Segments.AddRange([
                ((ChatMessageDescriptor)image.Content).Segments[1],
                new() { Kind = SegmentKind.Audio, InlineBytes = [1, 2], Mime = "audio/wav", AudioFormat = "wav" },
                new() { Kind = SegmentKind.Video, InlineBytes = [3, 4], Mime = "video/mp4" }
            ]);
            var mainModel = Model("main"); mainModel.SupportsAudio = true; mainModel.SupportsVideo = true;
            var reply = await registry.ChatAsync(client, mainModel, messages, 0, contextualTools: context, executionModel: Model("worker", false), files: files);
            Check(reply == "主模型看图并回答" && read.Calls == 1 && blocked.Calls == 0, "Delegation bypassed contextual permissions.");
            var main = upstream.Requests.Where(r => ModelOf(r) == "main").ToArray();
            var worker = upstream.Requests.Where(r => ModelOf(r) == "worker").ToArray();
            PrefixUnchanged(main[0], main[1]); PrefixUnchanged(worker[0], worker[1]); PrefixUnchanged(worker[1], worker[2]);
            Check(worker.All(r => !r.GetRawText().Contains("image_url") && !r.GetRawText().Contains("input_audio") && !r.GetRawText().Contains("video_url")) &&
                worker[^1].GetRawText().Contains("not authorized"), "Text-only worker received unsupported media or lost a refusal.");
            Check(main[^1].GetRawText().Contains("image_url") && main[^1].GetRawText().Contains(file.file_id) &&
                main[^1].GetRawText().Contains("answer.csv") && !main[^1].GetRawText().Contains(root), "Parent lost image/file metadata or received a host path.");

            using var readOnlyUpstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
                ? step == 1 ? Delegate() : Text("readonly answer") : step == 1 ? Call("r", "read") : Text("read done")));
            using var readOnlyClient = Client(readOnlyUpstream);
            using var readOnlyRegistry = new ChatToolRegistry();
            var permitted = new ReadProbe("read"); var denied = new Probe("write");
            readOnlyRegistry.Register(permitted); readOnlyRegistry.Register(denied);
            Check(await readOnlyRegistry.ChatAsync(readOnlyClient, Model("main"), Messages(), 3, readOnlyOnly: true,
                executionModel: Model("worker")) == "readonly answer", "Readonly delegation failed.");
            Check(permitted.Calls == 1 && denied.Calls == 0 && readOnlyUpstream.Requests.Where(r => ModelOf(r) == "worker")
                .All(r => ToolNames(r).SequenceEqual(["read"])), "Readonly execution exposed action tools.");
            Console.WriteLine("PASS: DelegatedAttachmentsAndPermissionsAsync");
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task DelegatedCompactionIsolationAsync()
    {
        using var upstream = new Upstream((request, step, token) => Task.FromResult(ModelOf(request) == "main"
            ? step == 1 ? Delegate() : Text("main compacted answer")
            : !request.TryGetProperty("tools", out _) ? Text("已执行查询，结果是 42。")
            : step == 1 ? Call("read-1", "read") : Text("最终交接 42")));
        using var client = Client(upstream);
        using var registry = new ChatToolRegistry { ContextOptions = new ToolContextOptions(
            ClearAfterTokens: int.MaxValue, CompactAfterTokens: 2500) };
        var read = new ReadProbe("read") { Result = "PRIVATE_BEFORE_COMPACTION" + new string('x', 12000) };
        registry.Register(read);
        var trace = new List<OpenAiMessage>();
        Check(await registry.ChatAsync(client, Model("main"), Messages(), 0, executionModel: Model("worker"),
            executionTranscript: trace) == "main compacted answer", "Executor failed to resume after compaction.");
        var parent = upstream.Requests.Where(r => ModelOf(r) == "main").ToArray();
        PrefixUnchanged(parent[0], parent[1]);
        var child = upstream.Requests.Where(r => ModelOf(r) == "worker").ToArray();
        Check(child.Length == 3 && !child[1].TryGetProperty("tools", out _) &&
            TranscriptText(child[2]).Contains(ToolContextManager.CompactedPrefix) &&
            !child[2].GetRawText().Contains("PRIVATE_BEFORE_COMPACTION"), "Executor compaction did not replace its own loop transcript.");
        Check(trace.Single(m => m.Role == "tool").Content is string result && result.Length > 12000 && read.Calls == 1,
            "Compaction changed the out-of-band execution evidence or repeated work.");
        Check(!TranscriptText(parent[^1]).Contains(ToolContextManager.CompactedPrefix), "Executor compaction rewrote the main transcript.");
        Console.WriteLine("PASS: DelegatedCompactionIsolationAsync");
    }

    internal static async Task DelegatedRetryAndCancellationAsync()
    {
        foreach (var exhaust in new[] { false, true })
        {
            using var upstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
                ? step <= 2 ? Delegate() : Text("main after retry")
                : step == 1 ? Call("write-1", "write") : step == 2 || exhaust ? "{\"choices\":" : Text("write done")));
            using var client = Client(upstream);
            using var registry = new ChatToolRegistry(requestAttempts: 2, retryDelayMs: 100);
            var tool = new Probe("write") { Result = "{\"stdout\":\"" + new string('x', 1000) + "\",\"command_id\":\"must-preserve-command\",\"state\":\"running\"}" }; registry.Register(tool);
            Check(await registry.ChatAsync(client, Model("main"), Messages(), 0, executionModel: Model("worker")) == "main after retry", "Worker failure did not return control.");
            var child = upstream.Requests.Where(r => ModelOf(r) == "worker").ToArray();
            Check(tool.Calls == 1 && child.Length == 3 && child[1].GetRawText() == child[2].GetRawText(), "Continuation retry or repeated assignment replayed a tool.");
            var parent = upstream.Requests.Where(r => ModelOf(r) == "main").ToArray();
            PrefixUnchanged(parent[0], parent[1]); PrefixUnchanged(parent[1], parent[2]);
            Check(parent[^1].GetRawText().Contains(exhaust ? "interrupted" : "returned") && parent[^1].GetRawText().Contains("write"), "Handoff lost completion/failure evidence.");
            Check(parent[^1].GetRawText().Contains("must-preserve-command"), "A failed handoff lost the running command ID beyond the record preview.");
        }
        // Empty final replies must not escape into the outer fallback, which rebuilds/replays a whole turn.
        using (var emptyUpstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
            ? step == 1 ? Delegate() : Text("") : step == 1 ? Call("once", "write") : Text("done"))))
        using (var emptyClient = Client(emptyUpstream))
        using (var emptyRegistry = new ChatToolRegistry(requestAttempts: 2, retryDelayMs: 100))
        {
            var once = new Probe("write"); emptyRegistry.Register(once);
            var failed = false;
            try { await emptyRegistry.ChatAsync(emptyClient, Model("main"), Messages(), 0, executionModel: Model("worker")); }
            catch (ToolRoundResponseFailedException) { failed = true; }
            Check(failed && once.Calls == 1 && emptyUpstream.Requests.Count(r => ModelOf(r) == "main") == 3,
                "Empty main reply bypassed same-step retry protection after executing tools.");
        }
        using var cancellation = new CancellationTokenSource();
        using var cancelUpstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main" ? Delegate() : Call("write-1", "write")));
        using var cancelClient = Client(cancelUpstream);
        using var cancelRegistry = new ChatToolRegistry();
        var cancelledTool = new Probe("write") { Run = token => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult("unreachable"); } };
        cancelRegistry.Register(cancelledTool);
        var stopped = false;
        try { await cancelRegistry.ChatAsync(cancelClient, Model("main"), Messages(), 0, ct: cancellation.Token, executionModel: Model("worker")); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { stopped = true; }
        Check(stopped && cancelledTool.Calls == 1 && cancelUpstream.Requests.Count == 2, "Cancellation did not stop both model loops.");
        Console.WriteLine("PASS: DelegatedRetryAndCancellationAsync");
    }

    internal static async Task ConfiguredChatAndHistoryAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-execution-chat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var plugin = new AiChatPlugin();
        try
        {
            object? Default(Type type) => type == typeof(void) ? null : type == typeof(Task) ? Task.CompletedTask :
                type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)
                    ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GetGenericArguments()[0])
                        .Invoke(null, [type.GetGenericArguments()[0].IsValueType ? Activator.CreateInstance(type.GetGenericArguments()[0]) : null])
                    : type.IsValueType ? Activator.CreateInstance(type) : null;
            var configContext = DispatchProxy.Create<IConfigContext, TestProxy>();
            ((TestProxy)(object)configContext).Call = (m, _) => m.Name == "get_ConfigPath" ? Path.Combine(root, "config.toml") : Default(m.ReturnType);
            var messageContext = DispatchProxy.Create<IMessageContext, TestProxy>();
            var delivered = new List<string>();
            ((TestProxy)(object)messageContext).Call = (m, values) => {
                if (m.Name == "SendMessageAsync" && values is not null)
                    foreach (var list in values.OfType<IEnumerable<MessageSegment>>()) delivered.AddRange(list.OfType<TextSegment>().Select(s => s.Text));
                return m.Name == "GetHistoryMessagesAsync" ? Task.FromResult<IReadOnlyList<MessageEvent>>([]) : Default(m.ReturnType);
            };
            var context = DispatchProxy.Create<IBotContext, TestProxy>();
            ((TestProxy)(object)context).Call = (m, _) => m.Name switch {
                "get_Config" => configContext, "get_Message" => messageContext, "get_InstanceId" => "i", "get_Platform" => "qq", _ => Default(m.ReturnType)
            };
            var config = new PluginConfig();
            config.Default.Model = "main"; config.Default.DefaultChatMode = "shared";
            config.Models = [Model("main"), Model("worker")]; config.ToolUse.ExecutionModel = "worker";
            config.ToolUse.PluginTools.Enabled = false;
            config.History.GroupContextMessages = 0;
            typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, config);
            typeof(PluginBase).GetProperty("Context", Flags)!.SetValue(plugin, context);
            typeof(AiChatPlugin).GetMethod("ApplyConfigDerivatives", Flags)!.Invoke(plugin, [true]);
            var tool = new ReadProbe("probe");
            ((ChatToolRegistry)typeof(AiChatPlugin).GetField("_tools", Flags)!.GetValue(plugin)!).Register(tool);
            var turn = 0;
            using var upstream = new Upstream((request, step, _) => Task.FromResult(ModelOf(request) == "main"
                ? step % 2 == 1 ? Delegate("task " + ++turn) : Text("最终回答 " + turn)
                : step % 2 == 1 ? Call("actual-" + turn, "probe") : Text("执行完成 " + turn)));
            var client = (OpenAiClient)typeof(AiChatPlugin).GetField("_openAi", Flags)!.GetValue(plugin)!;
            ((Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", Flags)!.GetValue(client)!)["https://example.invalid/v1"] = new HttpClient(upstream);
            var keyMethod = typeof(AiChatPlugin).GetMethod("ResolveConversationKey", Flags)!;
            var group = Enum.Parse(keyMethod.GetParameters()[0].ParameterType, "Group");
            var key = (ConversationKey)keyMethod.Invoke(plugin, [group, "g", "alice"])!;
            for (var i = 0; i < 2; i++)
            {
                var message = new MessageEvent { Platform = "qq", InstanceId = "i", SelfId = "bot", MessageId = "m" + i,
                    Channel = Channel.Group("g"), Sender = new User("alice"), Segments = [new TextSegment("do work")], Timestamp = DateTimeOffset.UtcNow };
                await (Task)typeof(AiChatPlugin).GetMethod("ProcessAiAsync", Flags)!.Invoke(plugin, [message, key, null, true, true, null])!;
            }
            var store = (ConversationStore)typeof(AiChatPlugin).GetField("_conversations", Flags)!.GetValue(plugin)!;
            var history = await store.AcquireAsync(key);
            try
            {
                Check(tool.Calls == 2 && history.Turns.Count == 4, "Configured ProcessAi route did not run the executor and persist both replies.");
                var saved = string.Join("\n", history.Turns.SelectMany(t => t.Parts.OfType<TextPart>()).Select(p => p.Text));
                Check(saved.Contains("最终回答 1") && saved.Contains("最终回答 2") && saved.Contains("probe（") &&
                    !saved.Contains("delegate_tools（") && !saved.Contains("执行完成"), "History retained executor text instead of actual records/main answers.");
            }
            finally { store.Release(key); }
            var parents = upstream.Requests.Where(r => ModelOf(r) == "main").ToArray();
            Check(parents.Length == 4, "Configured chat made unexpected main requests.");
            Check(parents[0].GetProperty("tools").GetRawText() == parents[2].GetProperty("tools").GetRawText() &&
                parents[0].GetProperty("messages")[0].GetRawText() == parents[2].GetProperty("messages")[0].GetRawText(), "Schemas/system changed between configured chat turns.");
            var previous = parents[0].GetProperty("messages");
            var next = parents[2].GetProperty("messages");
            for (var i = 0; i < previous.GetArrayLength() - 1; i++)
                Check(previous[i].GetRawText() == next[i].GetRawText(), "Configured chat replaced the reusable history prefix on the next turn.");
            PrefixUnchanged(parents[0], parents[1]); PrefixUnchanged(parents[2], parents[3]);
            var usage = (UsageStats)typeof(AiChatPlugin).GetField("_usage", Flags)!.GetValue(plugin)!;
            var recorded = usage.Recent(20);
            Check(recorded.Count(r => r.Model == "main" && r.Purpose == "chat") == 4 &&
                recorded.Count(r => r.Model == "worker" && r.Purpose == "tool_execution") == 4,
                "Executor usage was attributed to the main model or lost its independent purpose.");
            Check(recorded.Any(r => r.Purpose == "tool_execution" && r.CommonMessages > 0),
                "Executor requests were not compared within their own cache prefix chain.");
            Console.WriteLine("PASS: ConfiguredChatAndHistoryAsync");
        }
        finally
        {
            await plugin.OnUnload();
            Directory.Delete(root, true);
        }
    }

    private sealed class Upstream(Func<JsonElement, int, CancellationToken, Task<string>> reply) : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _steps = new(StringComparer.Ordinal);
        internal List<JsonElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = body.RootElement.Clone(); Requests.Add(json);
            var model = ModelOf(json); var step = _steps[model] = _steps.GetValueOrDefault(model) + 1;
            return new(HttpStatusCode.OK) { Content = new StringContent(await reply(json, step, ct), Encoding.UTF8, "application/json") };
        }
    }
    private class Probe(string name) : IChatTool, IToolAttachments
    {
        internal int Calls { get; private set; }
        internal string Result { get; init; } = "actual tool result";
        internal IReadOnlyList<OpenAiMessage> Images { get; init; } = [];
        internal Func<CancellationToken, Task<string>>? Run { get; init; }
        private bool _taken;
        public OpenAiTool Definition { get; } = new() { Function = new() { Name = name, Description = name, Parameters = new { type = "object" } } };
        public string SystemPrompt => name;
        public int MaxCallsPerTurn => int.MaxValue;
        public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default) { Calls++; return Run?.Invoke(ct) ?? Task.FromResult(Result); }
        public IReadOnlyList<OpenAiMessage> TakeAttachments() { if (_taken || Calls == 0) return []; _taken = true; return Images; }
        public void Dispose() { }
    }
    private sealed class ReadProbe(string name) : Probe(name), IReadOnlyChatTool;
}
