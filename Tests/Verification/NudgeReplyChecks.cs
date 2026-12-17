using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

/// <summary>
/// 戳一戳按对方发来的一条消息走正常聊天流程：带上会话历史、可以调用 poke_user 戳回去、回复写进历史，
/// 不引用并不存在的原消息；同一个人连续戳只回应一次。
/// </summary>
internal static class NudgeReplyChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed class Upstream : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public Func<int, string, object> Reply { get; set; } = (_, _) => Text("好的");
        public Func<CancellationToken, Task>? BeforeReply { get; set; }

        public static object Text(string text) => new { role = "assistant", content = text };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // 请求体里的中文是 \uXXXX 转义，解开后再按原文匹配。
            var body = System.Text.RegularExpressions.Regex.Unescape(await request.Content!.ReadAsStringAsync(ct));
            Requests.Add(body);
            if (BeforeReply is not null) await BeforeReply(ct);
            var message = Reply(Requests.Count - 1, body);
            var response = JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, message, finish_reason = "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 1 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }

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

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> call) where T : class
    {
        var proxy = DispatchProxy.Create<T, TestProxy>();
        ((TestProxy)(object)proxy).Call = call;
        return proxy;
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-nudge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var stopping = new CancellationTokenSource();
        try
        {
            var sent = new List<(Channel Channel, string Text)>();
            var pokes = new List<(string Group, string User)>();
            var reactions = new List<(string Group, string Message, string Reaction, QReactionType Type, bool Add)>();
            TaskCompletionSource? reactionAdded = null;
            var reactionSupported = true;
            string Describe(IEnumerable<MessageSegment> segments) => string.Concat(segments.Select(s => s switch
            {
                TextSegment t => t.Text, MentionSegment m => "@" + m.UserId, _ => ""
            }));
            var msg = Proxy<IMessageContext>((m, args) =>
            {
                if (m.Name == "GetHistoryMessagesAsync") return Task.FromResult<IReadOnlyList<MessageEvent>>([]);
                if (args is [MessageEvent { MessageId: var id }, ..] && id.StartsWith(AiChatPlugin.NudgeMessagePrefix))
                    throw new InvalidOperationException("A nudge has no original message to reply to or quote.");
                if (m.Name is "SendMessageAsync" && args is [Channel channel, MessageSegment[] segments])
                {
                    sent.Add((channel, Describe(segments)));
                    return Task.FromResult(new SentMessage("sent"));
                }
                if (m.Name is "ReplyAsync" or "QuoteReplyAsync" && args is [MessageEvent original, ..])
                {
                    sent.Add((original.Channel, args[1] as string ?? Describe((MessageSegment[])args[1]!)));
                    return Task.FromResult(new SentMessage("sent"));
                }
                return Default(m.ReturnType);
            });
            var groupApi = Proxy<IQGroupApi>((m, args) =>
            {
                if (m.Name == "SendNudgeAsync") { pokes.Add(((string)args![0]!, (string)args[1]!)); return Task.CompletedTask; }
                if (m.Name == "SendMessageReactionAsync" && args is [string g, string mid, string reaction, QReactionType type, bool add, CancellationToken])
                { reactions.Add((g, mid, reaction, type, add)); reactionAdded?.TrySetResult(); return Task.CompletedTask; }
                if (m.Name == "SendMessageReactionAsync" && args is [string groupId, string messageId, string face, bool adding, CancellationToken])
                { reactions.Add((groupId, messageId, face, default, adding)); reactionAdded?.TrySetResult(); return Task.CompletedTask; }
                return Default(m.ReturnType);
            });
            var config = Proxy<IConfigContext>((m, _) => m.Name == "get_ConfigPath" ? Path.Combine(root, "config.toml") : Default(m.ReturnType));
            var lifetime = Proxy<IPluginLifetime>((m, _) => m.Name == "get_Stopping" ? stopping.Token : Default(m.ReturnType));
            var ctx = Proxy<IBotContext>((m, args) => m.Name switch
            {
                "get_Message" => msg,
                "get_Config" => config,
                "get_Lifetime" => lifetime,
                "get_InstanceId" => "qq-group",
                "get_Platform" => "qq",
                "GetAdapterExtension" when m.ReturnType == typeof(IQGroupApi) => reactionSupported ? groupApi : null,
                _ => Default(m.ReturnType)
            });

            var plugin = new AiChatPlugin();
            var settings = new PluginConfig();
            settings.Default.Model = "test";
            settings.Models = [new ModelEntry { Name = "test", BaseUrl = "https://example.invalid/v1", ApiKey = "test" }];
            settings.Behaviour.ReplyMode = "answer";
            settings.ToolUse.Enabled = true;
            settings.ToolUse.PluginTools.Enabled = false;
            typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, settings);
            typeof(PluginBase).GetProperty("Context", Flags)!.SetValue(plugin, ctx);
            typeof(AiChatPlugin).GetMethod("ApplyConfigDerivatives", Flags)!.Invoke(plugin, [true]);
            var upstream = new Upstream();
            var client = (OpenAiClient)typeof(AiChatPlugin).GetField("_openAi", Flags)!.GetValue(plugin)!;
            ((Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", Flags)!.GetValue(client)!)["https://example.invalid/v1"] =
                new HttpClient(upstream);

            var handleNudge = typeof(AiChatPlugin).GetMethod("HandleQqNudgeAsync", Flags)!;
            Task Nudge(object raw, Channel channel) => (Task)handleNudge.Invoke(plugin, [new PlatformEvent
            {
                Kind = raw is QGroupNudge ? QEventKinds.GroupNudge : QEventKinds.FriendNudge,
                Platform = "qq", InstanceId = "qq-group", SelfId = "bot", Channel = channel, Raw = raw
            }])!;
            var process = typeof(AiChatPlugin).GetMethod("ProcessAiAsync", Flags)!;
            var resolveKey = typeof(AiChatPlugin).GetMethod("ResolveConversationKey", Flags)!;
            var groupScene = Enum.Parse(resolveKey.GetParameters()[0].ParameterType, "Group");
            Task Say(string id, string text) => (Task)process.Invoke(plugin, [new MessageEvent
            {
                Platform = "qq", InstanceId = "qq-group", SelfId = "bot", MessageId = id, Channel = Channel.Group("123"),
                Sender = new User("10001") { Name = "alice" }, Segments = [new TextSegment(text)], Timestamp = DateTimeOffset.UtcNow
            }, resolveKey.Invoke(plugin, [groupScene, "123", "10001"]), null, true, true, null])!;

            var group = new QGroupNudge { GroupId = "123", SenderId = "10001", ReceiverId = "bot", EventId = "e1" };
            settings.Behaviour.ReplyToNudge = false;
            await Nudge(group, Channel.Group("123"));
            Check(upstream.Requests.Count == 0 && sent.Count == 0, "Nudge replies must be off when disabled.");
            settings.Behaviour.ReplyToNudge = true;

            await Nudge(group with { ReceiverId = "other" }, Channel.Group("123"));
            await Nudge(group with { SenderId = "bot" }, Channel.Group("123"));
            Check(upstream.Requests.Count == 0, "Pokes between other users and pokes by the bot must be ignored.");

            // 先聊一句，戳一戳的请求必须带上这段历史。
            await Say("m1", "我叫小明，记住哦");
            sent.Clear();
            upstream.Reply = (index, body) => index switch
            {
                1 => new
                {
                    role = "assistant", content = (string?)null,
                    tool_calls = new[] { new { id = "c1", type = "function", function = new { name = "poke_user", arguments = "{}" } } }
                },
                _ => Upstream.Text("小明戳我干嘛")
            };
            await Nudge(group, Channel.Group("123"));
            Check(upstream.Requests.Count == 3, $"Nudge must run one chat turn with a tool round, got {upstream.Requests.Count - 1} requests.");
            var nudgeRequest = upstream.Requests[1];
            Check(nudgeRequest.Contains("我叫小明") && nudgeRequest.Contains("[戳一戳"), "Nudge request must carry the conversation history and the poke.");
            Check(nudgeRequest.Contains("\"poke_user\""), "poke_user must be offered to the model.");
            Check(pokes is [("123", "10001")], "poke_user without user_id must poke the current speaker back in the same group.");
            Check(sent is [(var channel, var text)] && channel == Channel.Group("123") && text.Contains("小明戳我干嘛"),
                "The nudge reply must be sent to the group without quoting.");

            await Nudge(group with { EventId = "e2" }, Channel.Group("123"));
            Check(upstream.Requests.Count == 3, "Repeated pokes from the same person within the cooldown must be ignored.");

            upstream.Reply = (_, _) => Upstream.Text("好的");
            await Say("m2", "刚才干嘛了");
            Check(upstream.Requests[3].Contains("小明戳我干嘛") && upstream.Requests[3].Contains("[戳一戳"),
                "The poke and its reply must be saved into the conversation history.");
            Console.WriteLine("PASS: QQ pokes run as contextual chat turns, can be poked back, are saved to history, skip quoting and are throttled");

            // 贴表情：只接受 QQ 表里的 Emoji，按十进制码点发送；只贴表情不写文字时不发空消息。
            Check(ShiroBot.AiChatPlugin.Tools.ConversationToolSet.SingleEmojiCodePoint("❤️") == 0x2764 &&
                ShiroBot.AiChatPlugin.Tools.ConversationToolSet.SingleEmojiCodePoint("😂") == 0x1F602 &&
                ShiroBot.AiChatPlugin.Tools.ConversationToolSet.SingleEmojiCodePoint("👍🏻") is null &&
                ShiroBot.AiChatPlugin.Tools.ConversationToolSet.SingleEmojiCodePoint("a") is null, "Emoji code point parsing is wrong.");
            sent.Clear();
            var start = upstream.Requests.Count;
            upstream.Reply = (index, _) => (index - start) switch
            {
                0 => new
                {
                    role = "assistant", content = (string?)null,
                    tool_calls = new[]
                    {
                        new { id = "r1", type = "function", function = new { name = "react_message", arguments = "{\"emoji\":\"😂\"}" } },
                        new { id = "r2", type = "function", function = new { name = "react_message", arguments = "{\"emoji\":\"👍\",\"message_id\":\"301\"}" } },
                        new { id = "r3", type = "function", function = new { name = "react_message", arguments = "{\"emoji\":\"❤\"}" } },
                        new { id = "r4", type = "function", function = new { name = "react_message", arguments = "{\"emoji\":\"76\"}" } }
                    }
                },
                _ => Upstream.Text("")
            };
            await Say("303", "哈哈哈笑死");
            Check(upstream.Requests[start].Contains("\"react_message\""), "react_message must be offered in QQ groups.");
            Check(reactions.Count == 2 && reactions.Contains(("123", "303", "128514", QReactionType.Emoji, true)) &&
                reactions.Contains(("123", "301", "128077", QReactionType.Emoji, true)),
                "Reactions must target the current message by default and use QQ emoji code points; emoji QQ lacks (❤) and face numbers must be rejected.");
            Check(sent.Count == 0, "A reaction-only turn must not send an empty message: " + string.Join(" | ", sent.Select(x => x.Text)) + $" requests={upstream.Requests.Count - start}");
            Console.WriteLine("PASS: react_message adds QQ-supported emoji reactions to the current or a given message, rejects others, and reaction-only turns stay silent");

            async Task SlowRequestAdds373OnceAsync()
            {
                var delay = AiChatPlugin.SlowRequestReactionAfter;
                Check(delay == TimeSpan.FromSeconds(10), "The slow request reaction threshold must default to 10 seconds.");
                AiChatPlugin.SlowRequestReactionAfter = TimeSpan.FromMilliseconds(200);
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                reactionAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                upstream.Reply = (_, _) => Upstream.Text("慢请求完成");
                upstream.BeforeReply = async ct => { started.TrySetResult(); await release.Task.WaitAsync(ct); };
                reactions.Clear();
                var slow = Say("404", "等一会再回答");
                try
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(reactions.Count == 0, "Do not add the reaction as soon as a request starts.");
                    await reactionAdded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(!slow.IsCompleted && reactions is [("123", "404", "373", _, true)],
                        "A slow QQModel request must add face 373 once to the original group message while still waiting.");
                    release.TrySetResult();
                    await slow.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(reactions is [("123", "404", "373", _, true), ("123", "404", "373", _, false)] &&
                        sent.Any(item => item.Text.Contains("慢请求完成")),
                        "The slow reaction must be removed after the final answer without adding it again.");

                    reactions.Clear();
                    upstream.BeforeReply = null;
                    await Say("405", "马上回答");
                    await Task.Delay(TimeSpan.FromMilliseconds(400));
                    Check(reactions.Count == 0, "A completed fast request must not leave a delayed reaction behind.");

                    started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    upstream.BeforeReply = async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
                    var canceled = Say("406", "取消这条");
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var pendingRequests = (PendingAiRequests)typeof(AiChatPlugin).GetField("_pendingRequests", Flags)!.GetValue(plugin)!;
                    await pendingRequests.CancelBeforeReplyAsync(new MessageDeletedEvent
                    {
                        Platform = "qq", InstanceId = "qq-group", Channel = Channel.Group("123"), MessageId = "406"
                    });
                    await canceled.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(TimeSpan.FromMilliseconds(400));
                    Check(reactions.Count == 0, "A canceled request must not add a delayed reaction.");

                    started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    reactionAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var canceledAfterReaction = Say("408", "贴完再取消");
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await reactionAdded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await pendingRequests.CancelBeforeReplyAsync(new MessageDeletedEvent
                    {
                        Platform = "qq", InstanceId = "qq-group", Channel = Channel.Group("123"), MessageId = "408"
                    });
                    await canceledAfterReaction.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(reactions is [("123", "408", "373", _, true), ("123", "408", "373", _, false)],
                        "Canceling a request after adding 373 must still remove it with a fresh cancellation token.");
                }
                finally
                {
                    release.TrySetResult();
                    upstream.BeforeReply = null;
                    reactionAdded = null;
                    AiChatPlugin.SlowRequestReactionAfter = delay;
                }
            }

            async Task SlowReactionRequiresQqModelGroupAsync()
            {
                var react = typeof(AiChatPlugin).GetMethod("ReactToSlowRequestAsync", Flags)!;
                var current = new MessageEvent { Platform = "qq", InstanceId = "qq-group", MessageId = "407",
                    Channel = Channel.Group("123"), Sender = new User("10001"), Segments = [] };
                reactions.Clear();
                using var pending = new PendingAiRequest(() => { });
                foreach (var unsupported in new[] { current with { Platform = "discord" },
                    current with { Channel = Channel.Direct("10001") }, current with { MessageId = AiChatPlugin.NudgeMessagePrefix + "e3" } })
                    await ((Task)react.Invoke(plugin, [unsupported, pending, pending.Token])!).WaitAsync(TimeSpan.FromSeconds(1));
                reactionSupported = false;
                try { await ((Task)react.Invoke(plugin, [current, pending, pending.Token])!).WaitAsync(TimeSpan.FromSeconds(1)); }
                finally { reactionSupported = true; }
                Check(reactions.Count == 0, "Only QQModel group messages with a real source message can receive the slow reaction.");
            }

            await SlowRequestAdds373OnceAsync();
            await SlowReactionRequiresQqModelGroupAsync();
            Console.WriteLine("PASS: slow QQModel requests add 373 once and remove it on completion or cancellation; fast and unsupported requests do not react");
        }
        finally
        {
            await stopping.CancelAsync();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
