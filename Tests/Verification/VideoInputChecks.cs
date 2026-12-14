using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

internal static class VideoInputChecks
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static async Task RunAsync()
    {
        await CollectAndUploadVideoAsync();
    }

    private static async Task CollectAndUploadVideoAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-video-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Container headers exercise type detection; live checks use a complete H.264 fixture.
        var mp4 = new byte[] { 0, 0, 0, 24 }.Concat("ftypisom"u8.ToArray()).Concat(new byte[32]).ToArray();
        using var listener = new HttpListener();
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        var url = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(url); listener.Start();
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var request = await listener.GetContextAsync().WaitAsync(stop.Token);
                    var path = request.Request.Url!.AbsolutePath;
                    if (path == "/missing") request.Response.StatusCode = 404;
                    else if (path == "/large") request.Response.ContentLength64 = 2048;
                    else await request.Response.OutputStream.WriteAsync(path == "/invalid" ? "not a video"u8.ToArray() : mp4);
                    request.Response.Close();
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var original = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "old", Channel = Channel.Group("g"),
                Sender = new User("alice"), Segments = [new VideoSegment(url)] };
            var messages = DispatchProxy.Create<IMessageContext, TestProxy>();
            ((TestProxy)(object)messages).Call = (method, _) => method.Name switch
            {
                "GetMessageAsync" => Task.FromResult<MessageEvent?>(original),
                "GetResourceUrlAsync" => Task.FromResult<string?>(url),
                _ => throw new NotSupportedException(method.Name)
            };
            var bot = DispatchProxy.Create<IBotContext, TestProxy>();
            IQFileApi? fileApi = null;
            ((TestProxy)(object)bot).Call = (method, _) => method.Name switch
            {
                "get_Message" => messages,
                "GetAdapterExtension" when method.GetGenericArguments().Single() == typeof(IQFileApi) => fileApi,
                _ => null
            };
            using var fetcher = new ResourceFetcher(5, 10000, 10000, "");
            var config = new ResourcesSection { MaxVideoBytes = 1024 };
            var cache = new ResourceCache(root, "cache", 1);
            var collector = new ResourceCollector(bot, fetcher, cache, config);
            var parts = await collector.CollectAsync(original with { MessageId = "new", Segments = [new TextSegment("看看"),
                new VideoSegment("") { ResourceId = "video-id" }, new QuoteSegment("old"), new FileSegment(url) { FileName = "CLIP.MP4" }] });
            Check(parts.OfType<VideoPart>().Count() == 3 && parts.OfType<TextPart>().First().Text == "看看"
                && parts.OfType<TextPart>().Any(p => p.Text.Contains("引用原作者")), "Direct/resource-ID, quoted and file video must be collected in order.");
            var collectQq = typeof(ResourceCollector).GetMethod("CollectQqSegmentsAsync", Flags)!;
            var forwarded = await (Task<List<ChatPart>>)collectQq.Invoke(collector,
                [new QIncomingSegment[] { new QIncomingVideo("id", url) }, original, 1, CancellationToken.None])!;
            Check(forwarded.Single() is VideoPart { Mime: "video/mp4" }, "Forwarded QQ video must retain the actual video.");

            fileApi = DispatchProxy.Create<IQFileApi, TestProxy>();
            var fileRequests = new List<(string Method, string[] Args)>();
            ((TestProxy)(object)fileApi).Call = (method, args) =>
            {
                fileRequests.Add((method.Name, args!.OfType<string>().ToArray()));
                return Task.FromResult(url);
            };
            var file = new FileSegment("") { ResourceId = "file-id", FileName = "clip.mp4" };
            Check((await collector.CollectAsync(original with { Segments = [file] })).Single() is VideoPart, "QQ group file video failed.");
            var direct = original with { Channel = Channel.Direct("alice"), Segments = [file],
                Raw = new QFriendMessage { PeerId = "alice", MessageId = "old", SenderId = "alice", Friend = new QFriend { UserId = "alice" },
                    Segments = [new QIncomingFile("file-id", "clip.mp4", mp4.Length) { FileHash = "private-hash" }] } };
            Check((await collector.CollectAsync(direct)).Single() is VideoPart
                && fileRequests[0].Method == "GetGroupFileDownloadUrlAsync" && fileRequests[0].Args.SequenceEqual(["g", "file-id"])
                && fileRequests[1].Method == "GetPrivateFileDownloadUrlAsync" && fileRequests[1].Args.SequenceEqual(["alice", "file-id", "private-hash"]),
                "Video files must preserve QQ group/private peer IDs, file IDs and hashes.");

            var plugin = new AiChatPlugin();
            typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, new PluginConfig());
            var turn = new ChatTurn("user", parts, 1);
            var history = new[] { new ChatTurn("user", [forwarded.Single()], 0) };
            var descriptors = plugin.BuildVisionMessages("system", history, turn, false, supportsVideo: true);
            Check(descriptors.SelectMany(m => m.Segments).Count(s => s.Kind == SegmentKind.Video) == 3
                && descriptors[1].Segments.All(s => s.Kind != SegmentKind.Video), "Only current video may upload, independently of vision.");
            using (var content = new StreamingChatContent("gemini-4-hydrogen-low", descriptors))
            using (var body = JsonDocument.Parse(await content.ReadAsStringAsync()))
            {
                var videos = body.RootElement.GetProperty("messages")[2].GetProperty("content").EnumerateArray()
                    .Where(s => s.GetProperty("type").GetString() == "video_url").ToArray();
                Check(videos.Length == 3 && videos.All(s => s.GetProperty("video_url").GetProperty("url").GetString()
                    == "data:video/mp4;base64," + Convert.ToBase64String(mp4)), "Cached video must upload exact bytes and its MIME data URL.");
            }
            var inline = new ChatTurn("user", [new VideoPart(null, "video/mp4", mp4.Length, mp4),
                new AudioPart(null, "wav", 4, InlineBytes: "RIFF"u8.ToArray())], 2);
            using (var content = new StreamingChatContent("gemini-4-hydrogen-low",
                plugin.BuildVisionMessages("s", [], inline, true, supportsAudio: true, supportsVideo: true)))
            using (var body = JsonDocument.Parse(await content.ReadAsStringAsync()))
            {
                var segments = body.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
                Check(segments[0].GetProperty("video_url").GetProperty("url").GetString() == "data:video/mp4;base64," + Convert.ToBase64String(mp4)
                    && segments[1].GetProperty("input_audio").GetProperty("data").GetString() == "UklGRg==",
                    "Inline fallback video and audio must coexist without changing either wire format.");
            }
            Check(plugin.BuildVisionMessages("s", [], turn, true).SelectMany(m => m.Segments).All(s => s.Kind != SegmentKind.Video)
                && new ModelEntry { Name = "gemini-4-hydrogen-low" }.AcceptsVideo
                && !new ModelEntry { Name = "gemini-4-hydrogen-low", SupportsVideo = false }.AcceptsVideo
                && !new ModelEntry { Name = "other" }.AcceptsVideo && new ModelEntry { Name = "other", SupportsVideo = true }.AcceptsVideo,
                "Disabled video and model overrides must be honored.");
            using (var upstream = new OpenAiClient(5, ""))
            {
                var handler = new StubHandler(_ => "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"红绿蓝\"}}]}");
                var clients = (Dictionary<string, HttpClient>)typeof(OpenAiClient).GetField("_clients", Flags)!.GetValue(upstream)!;
                clients["https://example.invalid/v1"] = new HttpClient(handler);
                var model = new ModelEntry { Name = "gemini-4-hydrogen-low", BaseUrl = "https://example.invalid/v1", ApiKey = "fixture" };
                Check(await upstream.ChatAsync(new DefaultSection(), model, StreamingChatContent.CreateRequest(model.Name, descriptors)) == "红绿蓝"
                    && handler.Requests.Single().GetProperty("messages")[2].GetProperty("content").EnumerateArray()
                        .Count(s => s.GetProperty("type").GetString() == "video_url") == 3, "Actual client must send video and read the response.");
            }
            var store = new ConversationStore(root, true);
            var key = new ConversationKey("test", ChatScene.Group, "g", "u");
            var state = await store.AcquireAsync(key);
            try
            {
                await store.AppendTurnsAsync(state, turn, new ChatTurn("assistant", [new TextPart("收到")], 2));
                Check(state.Turns[0].Parts.All(p => p is not VideoPart)
                    && state.Turns[0].Parts.OfType<TextPart>().Count(p => p.Text == VideoPart.Placeholder) == 3,
                    "History must strip all videos and preserve their positions.");
            }
            finally { store.Release(key); }
            var reloaded = await store.AcquireAsync(key);
            try { Check(reloaded.Turns[0].Parts.All(p => p is not VideoPart), "Persisted history must not reload video payloads."); }
            finally { store.Release(key); }
            foreach (var path in new[] { "large", "missing", "invalid" })
                Check((await collector.CollectAsync(original with { Segments = [new VideoSegment(url + path)] })).Single()
                    is TextPart text && text.Text.StartsWith("[视频读取失败："), "Failed/oversized/malformed videos need an explicit error.");
            Check((await collector.CollectAsync(original with { Segments = [new FileSegment(url) { FileName = "clip.mp4", FileSize = 2048 }] })).Single()
                is TextPart { Text: "[视频文件 clip.mp4 超出大小限制]" }, "Declared video size limit must be enforced before downloading.");
            Check(MimeGuesser.SniffVideoMime(new byte[] { 0x1a, 0x45, 0xdf, 0xa3, 1 }) == "video/webm"
                && MimeGuesser.SniffVideoMime(new byte[] { 0, 0, 0, 20 }.Concat("ftypqt  "u8.ToArray()).ToArray()) == "video/quicktime"
                && MimeGuesser.SniffVideoMime([]) is null, "MP4/MOV/WebM MIME detection must not trust filenames.");
            Console.WriteLine("PASS: CollectAndUploadVideoAsync (direct/resource ID/quote/forward/file, exact cached/inline uploads, mixed audio, model overrides, history, limits/errors)");
        }
        finally { stop.Cancel(); await serving; listener.Stop(); Directory.Delete(root, true); }
    }

    public static async Task LiveAsync()
    {
        var baseUrl = Environment.GetEnvironmentVariable("AICHAT_PROBE_BASE_URL") ?? throw new InvalidOperationException("Missing probe endpoint.");
        var apiKey = Console.ReadLine() ?? throw new InvalidOperationException("Missing probe key on stdin.");
        var audioPath = Environment.GetEnvironmentVariable("AICHAT_PROBE_AUDIO")!;
        var videoPath = Environment.GetEnvironmentVariable("AICHAT_PROBE_VIDEO")!;
        var root = Path.Combine(Path.GetTempPath(), "aichat-media-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cache = new ResourceCache(root, "cache", 1);
            var audioBytes = await File.ReadAllBytesAsync(audioPath);
            var videoBytes = await File.ReadAllBytesAsync(videoPath);
            var normalized = await AudioInput.NormalizeAsync(audioBytes, new ResourcesSection(), default);
            var audioCache = await cache.StoreAsync(normalized.Bytes, ".wav", "audio/wav");
            var videoCache = await cache.StoreAsync(videoBytes, ".mp4", "video/mp4");
            var plugin = new AiChatPlugin();
            typeof(AiChatPlugin).GetField("_config", Flags)!.SetValue(plugin, new PluginConfig());
            var model = new ModelEntry { Name = "gemini-4-hydrogen-low", BaseUrl = baseUrl, ApiKey = apiKey };
            using var client = new OpenAiClient(90, "");
            foreach (var (kind, part, prompt) in new (string, ChatPart, string)[]
            {
                ("audio", new AudioPart(audioCache, "wav", normalized.Bytes.Length), "Transcribe the attached audio verbatim. Return only spoken words."),
                ("video", new VideoPart(videoCache, "video/mp4", videoBytes.Length), "List the background colors in the attached video in chronological order.")
            })
            {
                var descriptors = plugin.BuildVisionMessages("Answer concisely.", [], new ChatTurn("user", [new TextPart(prompt), part], 1),
                    true, supportsAudio: model.AcceptsAudio, supportsVideo: model.AcceptsVideo);
                var request = StreamingChatContent.CreateRequest(model.Name, descriptors, maxCompletionTokens: 1024);
                var answer = await client.ChatAsync(new DefaultSection(), model, request);
                Check(kind == "audio" ? answer.Contains("purple", StringComparison.OrdinalIgnoreCase) && answer.Contains("47")
                    : answer.Contains("red", StringComparison.OrdinalIgnoreCase) && answer.Contains("green", StringComparison.OrdinalIgnoreCase)
                        && answer.Contains("blue", StringComparison.OrdinalIgnoreCase), "Live " + kind + " was not understood: " + answer);
                Console.WriteLine("PASS: LiveAsync " + kind + " nonstream: " + answer);
                var streamed = await client.ChatIncrementalAsync(model, request, _ => Task.CompletedTask);
                Check(kind == "audio" ? streamed.Contains("purple", StringComparison.OrdinalIgnoreCase) && streamed.Contains("47")
                    : streamed.Contains("red", StringComparison.OrdinalIgnoreCase) && streamed.Contains("green", StringComparison.OrdinalIgnoreCase)
                        && streamed.Contains("blue", StringComparison.OrdinalIgnoreCase), "Live streamed " + kind + " was not understood: " + streamed);
                Console.WriteLine("PASS: LiveAsync " + kind + " streaming: " + streamed);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
