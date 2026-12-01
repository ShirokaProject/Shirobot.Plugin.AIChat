using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

/// <summary>
/// 同一会话里一个请求在跑长任务时：别人的请求不用等；同一个人的下一条排队；
/// 长任务可以先发进度；历史按完成顺序追加，各请求的前缀（system、工具、历史）保持可缓存。
/// </summary>
internal static class ConcurrentTurnChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed class Upstream(Func<JsonElement, Task<string>> reply) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement.Clone();
            lock (Requests) Requests.Add(root);
            var text = await reply(root);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>请求 JSON 默认把中文转义成 \uXXXX，按标记匹配前先转回可读文本。</summary>
    private static string Text(JsonElement element) => JsonSerializer.Serialize(element, Readable);

    private static string Completion(string text) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text } } },
        usage = new { prompt_tokens = 10, completion_tokens = 1 }
    });

    private const string ProgressCall =
        """{"choices":[{"message":{"role":"assistant","content":"","tool_calls":[{"id":"s1","type":"function","function":{"name":"send_message","arguments":"{\"text\":\"在查了，稍等\"}"}}]}}],"usage":{"prompt_tokens":10,"completion_tokens":1}}""";

    private static object? Default(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);
        }
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private static string Texts(object?[]? args) => string.Concat((args ?? []).SelectMany(arg => arg switch
    {
        string text => [text],
        IEnumerable<MessageSegment> segments => segments.OfType<TextSegment>().Select(segment => segment.Text),
        _ => []
    }));

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sent = new List<string>();
            var hangForward = false;
            var ctx = DispatchProxy.Create<IBotContext, TestProxy>();
            var msg = DispatchProxy.Create<IMessageContext, TestProxy>();
            var config = DispatchProxy.Create<IConfigContext, TestProxy>();
            ((TestProxy)(object)config).Call = (m, _) => m.Name == "get_ConfigPath" ? Path.Combine(root, "config.toml") : Default(m.ReturnType);
            ((TestProxy)(object)msg).Call = (m, args) =>
            {
                if (m.Name == "GetHistoryMessagesAsync") return Task.FromResult<IReadOnlyList<MessageEvent>>([]);
                if (hangForward && m.Name == "SendMessageAsync" && args?.OfType<IEnumerable<MessageSegment>>().Any(s => s.OfType<RawSegment>().Any()) == true)
                    return new TaskCompletionSource<SentMessage>().Task; // 合并转发永远不返回，模拟适配器挂住
                if (m.Name is "ReplyAsync" or "QuoteReplyAsync" or "SendMessageAsync" && Texts(args) is { Length: > 0 } text)
                    lock (sent) sent.Add(text);
                return Default(m.ReturnType);
            };
            ((TestProxy)(object)ctx).Call = (m, _) => m.Name switch
            {
                "get_Message" => msg,
                "get_Config" => config,
                "get_InstanceId" => "i",
                "get_Platform" => "qq",
                _ => Default(m.ReturnType)
            };

            var plugin = new AiChatPlugin();
            var settings = new PluginConfig();
            settings.Default.Model = "test";
            settings.Models = [new ModelEntry { Name = "test", BaseUrl = "https://example.invalid/v1", ApiKey = "test" }];
            settings.Default.DefaultChatMode = "shared";
            settings.ToolUse.Enabled = true;
            settings.ToolUse.Memory.Enabled = false;
            settings.ToolUse.TimerTool.Enabled = false;
            settings.ToolUse.ImageGen.Enabled = false;
            settings.ToolUse.PluginTools.Enabled = false;
            settings.Behaviour.ReplyWithMention = false;
            typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, settings);
            typeof(PluginBase).GetProperty("Context", Flags)!.SetValue(plugin, ctx);
            typeof(AiChatPlugin).GetMethod("ApplyConfigDerivatives", Flags)!.Invoke(plugin, [true]);

            // 长任务第二轮被卡住，模拟耗时的联网检索。
            var longTaskBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLongTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            static bool HasToolResult(JsonElement request) =>
                request.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "tool");
            var upstream = new Upstream(async request =>
            {
                var raw = Text(request);
                if (raw.Contains("第三条")) return Completion("第三条的回答");
                if (raw.Contains("再调研Y"))
                {
                    if (!HasToolResult(request)) return ProgressCall;
                    secondBlocked.TrySetResult();
                    await releaseSecond.Task;
                    return Completion("Y 的结果");
                }
                if (raw.Contains("第二条")) return Completion("第二条的回答");
                if (raw.Contains("一加一")) return Completion("等于二");
                if (!HasToolResult(request)) return ProgressCall;
                longTaskBlocked.TrySetResult();
                await releaseLongTask.Task;
                return Completion("调研结果：X 的版本是 1.2.3");
            });
            var client = (OpenAiClient)typeof(AiChatPlugin).GetField("_openAi", Flags)!.GetValue(plugin)!;
            ((Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", Flags)!.GetValue(client)!)["https://example.invalid/v1"] =
                new HttpClient(upstream);

            var process = typeof(AiChatPlugin).GetMethod("ProcessAiAsync", Flags)!;
            var resolveKey = typeof(AiChatPlugin).GetMethod("ResolveConversationKey", Flags)!;
            var group = Enum.Parse(resolveKey.GetParameters()[0].ParameterType, "Group");
            var t0 = DateTimeOffset.UtcNow;
            Task Send(string id, string sender, string text)
            {
                var message = new MessageEvent
                {
                    Platform = "qq", InstanceId = "i", SelfId = "bot", MessageId = id, Channel = Channel.Group("g1"),
                    Sender = new User(sender) { Name = sender }, Segments = [new TextSegment(text)], Timestamp = t0
                };
                var key = resolveKey.Invoke(plugin, [group, "g1", sender]);
                return Task.Run(() => (Task)process.Invoke(plugin, [message, key, null, true, true, null])!);
            }
            List<JsonElement> RequestsWith(string marker)
            {
                lock (upstream.Requests) return upstream.Requests.Where(r => Text(r).Contains(marker)).ToList();
            }

            var longTask = Send("m1", "alice", "帮我调研X框架");
            await longTaskBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 1. 长任务进行中，别人的问题直接处理，不等长任务。
            var bobTask = Send("m2", "bob", "一加一等于几");
            try { await bobTask.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var store0 = (ConversationStore)typeof(AiChatPlugin).GetField("_conversations", Flags)!.GetValue(plugin)!;
                var locks0 = (System.Collections.IDictionary)typeof(ConversationStore).GetField("_locks", Flags)!.GetValue(store0)!;
                var global0 = (SemaphoreSlim)typeof(AiChatPlugin).GetField("_globalConcurrency", Flags)!.GetValue(plugin)!;
                throw new Exception($"bob blocked: upstream requests={upstream.Requests.Count}, bob reached={RequestsWith("一加一").Count}, " +
                    $"convo locks free={string.Join(",", locks0.Values.Cast<SemaphoreSlim>().Select(l => l.CurrentCount))}, global free={global0.CurrentCount}");
            }
            var bobRequest = RequestsWith("一加一").Single();
            var aliceFirst = upstream.Requests.First();
            string System(JsonElement r) => r.GetProperty("messages")[0].GetProperty("content").GetString()!;
            string Tools(JsonElement r) => r.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "";
            Check(System(bobRequest) == System(aliceFirst) && Tools(bobRequest) == Tools(aliceFirst),
                "Concurrent requests must share the same system prompt and tools so the prefix stays cacheable.");
            Check(Text(bobRequest).Contains("还有进行中的请求") && Text(bobRequest).Contains("帮我调研X框架"),
                "Other requests must learn that the long task is still in progress.");
            Check(!System(bobRequest).Contains("进行中"), "The in-progress list must stay out of the system prompt.");
            Check(Tools(aliceFirst).Contains("send_message"), "The progress tool must be offered.");

            // 2. 同一个人的下一条排队，长任务完成前不发请求。
            var aliceSecond = Send("m3", "alice", "第二条消息");
            await Task.Delay(300);
            Check(RequestsWith("第二条").Count == 0 && !aliceSecond.IsCompleted, "The same user's next message must wait for the previous one.");

            // 3. 放行长任务，之后第二条才处理。
            releaseLongTask.SetResult();
            await longTask.WaitAsync(TimeSpan.FromSeconds(10));
            await aliceSecond.WaitAsync(TimeSpan.FromSeconds(10));

            // 进度消息先于最终结果发出。
            List<string> sentSnapshot;
            lock (sent) sentSnapshot = [.. sent];
            var progressIndex = sentSnapshot.FindIndex(text => text.Contains("在查了"));
            var resultIndex = sentSnapshot.FindIndex(text => text.Contains("调研结果"));
            Check(progressIndex >= 0 && resultIndex > progressIndex,
                $"The progress message must be sent before the final result. Sent: {string.Join(" | ", sentSnapshot)}");

            // 长任务两轮请求之间前缀不变：第二轮以第一轮的全部消息开头。
            var aliceRounds = upstream.Requests.Where(r => !Text(r).Contains("一加一") && !Text(r).Contains("第二条")).ToList();
            Check(aliceRounds.Count == 2, $"The long task must take two requests, got {aliceRounds.Count}.");
            var firstMessages = aliceRounds[0].GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
            var secondMessages = aliceRounds[1].GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
            Check(secondMessages.Take(firstMessages.Count).SequenceEqual(firstMessages),
                "The long task's tool round must extend its first request without rewriting the prefix.");

            // 历史按完成顺序追加：bob 先完成，alice 的长任务其后，alice 第二条最后。
            var store = (ConversationStore)typeof(AiChatPlugin).GetField("_conversations", Flags)!.GetValue(plugin)!;
            var sharedKey = (ConversationKey)resolveKey.Invoke(plugin, [group, "g1", "alice"])!;
            var state = await store.AcquireAsync(sharedKey);
            List<string> turns;
            try { turns = state.Turns.Select(turn => string.Concat(turn.Parts.OfType<TextPart>().Select(part => part.Text))).ToList(); }
            finally { store.Release(sharedKey); }
            int IndexOf(string marker) => turns.FindIndex(text => text.Contains(marker));
            Check(turns.Count == 6 && IndexOf("一加一") < IndexOf("帮我调研X框架") && IndexOf("帮我调研X框架") < IndexOf("第二条消息"),
                $"History must be appended in completion order. Got: {string.Join(" | ", turns.Select(t => t.Length > 30 ? t[..30] : t))}");
            Check(turns[IndexOf("帮我调研X框架") + 1].Contains("send_message"), "The long task's history must record the progress message.");

            // 第二条请求的历史以 bob、alice 长任务的顺序出现，和磁盘上的历史一致（下一次请求的前缀与之相同）。
            var secondRaw = Text(RequestsWith("第二条").Single());
            Check(secondRaw.IndexOf("一加一", StringComparison.Ordinal) < secondRaw.IndexOf("帮我调研X框架", StringComparison.Ordinal),
                "Later requests must see history in the stored completion order.");

            var active = (ActiveTurns)typeof(AiChatPlugin).GetField("_activeTurns", Flags)!.GetValue(plugin)!;
            var userLocks = typeof(AiChatPlugin).GetField("_userTurnLocks", Flags)!.GetValue(plugin)!;
            Check(active.Snapshot(sharedKey).Count == 0 && (int)userLocks.GetType().GetProperty("Count")!.GetValue(userLocks)! == 0,
                "Finished requests must leave no in-progress entries or user locks behind.");
            // 同一用户排队有上限：上一条卡住时，先提示“还在处理”，超过上限就不再等，直接处理。
            var noticeAfter = AiChatPlugin.UserQueueNoticeAfter;
            var maxWait = AiChatPlugin.UserQueueMaxWait;
            AiChatPlugin.UserQueueNoticeAfter = TimeSpan.FromMilliseconds(200);
            AiChatPlugin.UserQueueMaxWait = TimeSpan.FromMilliseconds(800);
            try
            {
                var stuck = Send("m4", "alice", "再调研Y框架");
                await secondBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var third = Send("m5", "alice", "第三条消息");
                await third.WaitAsync(TimeSpan.FromSeconds(10));
                lock (sent) sentSnapshot = [.. sent];
                Check(!stuck.IsCompleted && sentSnapshot.Contains("上一条还在处理哦，再等等吧") && sentSnapshot.Any(t => t.Contains("第三条的回答")),
                    $"A stuck previous request must not hold the same user's next message forever. Sent: {string.Join(" | ", sentSnapshot.TakeLast(4))}");
                releaseSecond.SetResult();
                await stuck.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                AiChatPlugin.UserQueueNoticeAfter = noticeAfter;
                AiChatPlugin.UserQueueMaxWait = maxWait;
            }

            // 发送挂住：合并转发超时后改发普通文本，整条回复不会被适配器拖住。
            var sendTimeout = AiChatPlugin.SendTimeout;
            AiChatPlugin.SendTimeout = TimeSpan.FromMilliseconds(200);
            hangForward = true;
            try
            {
                var fold = typeof(AiChatPlugin).GetMethod("ReplyFoldableAsync", Flags)!;
                var longMessage = new MessageEvent
                {
                    Platform = "qq", InstanceId = "i", SelfId = "bot", MessageId = "m9", Channel = Channel.Group("g1"),
                    Sender = new User("carol") { Name = "carol" }, Segments = [new TextSegment("长回答")], Timestamp = t0
                };
                var before = sent.Count;
                var started = DateTime.UtcNow;
                await ((Task)fold.Invoke(plugin, [longMessage, true, "很长的回答" + new string('字', 300), 50])!).WaitAsync(TimeSpan.FromSeconds(5));
                List<string> after;
                lock (sent) after = sent.Skip(before).ToList();
                Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(3) && after.Any(t => t.Contains("很长的回答")),
                    "A hanging forward send must time out and fall back to plain text.");
            }
            finally
            {
                AiChatPlugin.SendTimeout = sendTimeout;
                hangForward = false;
            }
            Console.WriteLine("PASS: concurrent turns: others not blocked, same user queued (with notice and max wait), progress first, completion-order history, stable prefixes, send timeout fallback");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
