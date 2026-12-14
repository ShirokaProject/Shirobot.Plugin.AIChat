using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text.Json;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using SilkCodec.NET;

internal static class AudioInputChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static async Task RunAsync()
    {
        await SilkAndConversionLimitsAsync();
        await CollectAndUploadVoiceAsync();
    }

    public static async Task FfmpegConversionAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aichat-ogg-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "voice.ogg");
            var start = new System.Diagnostics.ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                         "sine=frequency=440:duration=2", "-c:a", "libopus", path }) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!;
            var errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Check(process.ExitCode == 0, "Cannot prepare OGG fixture: " + errors);
            var ogg = await File.ReadAllBytesAsync(path);
            var converted = await AudioInput.NormalizeAsync(ogg, new ResourcesSection(), default);
            Check(converted.Format == "wav" && converted.Bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && BinaryPrimitives.ReadInt32LittleEndian(converted.Bytes.AsSpan(24)) == 24000
                && converted.Bytes.Length is > 95000 and < 97000, "OGG was not converted to two seconds of 24 kHz WAV.");
            foreach (var config in new[] { new ResourcesSection { MaxAudioSeconds = 1 }, new ResourcesSection { MaxAudioBytes = 20000 } })
            {
                try
                {
                    await AudioInput.NormalizeAsync(ogg, config, default);
                    throw new Exception("FFmpeg conversion silently truncated oversized/long audio.");
                }
                catch (InvalidDataException) { }
            }
            Console.WriteLine("PASS: FfmpegConversionAsync (OGG Opus to WAV, output size and duration limits)");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task SilkAndConversionLimitsAsync()
    {
        var pcm = new byte[48000];
        for (var i = 0; i < pcm.Length / 2; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), (short)(10000 * Math.Sin(i * 2 * Math.PI * 440 / 24000)));
        foreach (var tencent in new[] { true, false })
        {
            var silk = new SilkEncoder(new SilkEncoderOptions { SampleRate = 24000, Tencent = tencent }).Encode(pcm);
            var result = await AudioInput.NormalizeAsync(silk, new ResourcesSection(), default);
            Check(result.Format == "wav" && result.Bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && result.Bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8), "SILK must become a real WAV.");
            Check(BinaryPrimitives.ReadInt32LittleEndian(result.Bytes.AsSpan(24)) == 24000
                && BinaryPrimitives.ReadInt16LittleEndian(result.Bytes.AsSpan(22)) == 1
                && result.Bytes.Length == pcm.Length + 44 && result.Bytes.Skip(44).Any(b => b != 0),
                "Decoded audio must be one second of nonempty 24 kHz mono PCM.");
            try
            {
                await AudioInput.NormalizeAsync(silk, new ResourcesSection { MaxAudioBytes = 10000 }, default);
                throw new Exception("Decoded SILK exceeded output size limit.");
            }
            catch (InvalidDataException) { }
            try
            {
                await AudioInput.NormalizeAsync(silk[..^1], new ResourcesSection(), default);
                throw new Exception("Truncated SILK accepted.");
            }
            catch (InvalidDataException) { }
        }
        try
        {
            await AudioInput.NormalizeAsync([], new ResourcesSection(), default);
            throw new Exception("Empty audio accepted.");
        }
        catch (InvalidDataException) { }
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        try
        {
            await AudioInput.NormalizeAsync(pcm, new ResourcesSection(), canceled.Token);
            throw new Exception("Canceled conversion continued.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: SilkAndConversionLimitsAsync (Tencent/standard SILK, PCM format/duration, decoded size, truncation, empty data, cancellation)");
    }

    private static async Task CollectAndUploadVoiceAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-voice-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var listener = new HttpListener();
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        var url = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(url); listener.Start();
        // Real 24 kHz MP3 sine fixture, without ID3 tags: exercises MPEG frame detection.
        var mp3 = Convert.FromBase64String("//NExAASeGp8P1gYAAu2SWgM7Z2w9d6p1juO8BfwznNJzOUxhLRopsTh+XyykpKSkpKTAEwfB8H31AhwfP5QMSnKB/h739Hv6Pf/DAPn6wICGgH+U9/QQQggwggAAACN//NExAkU6T6EV5toAMWe3U+6YWpHbFQwWnhgwNKjvisyUMLbPb18+BNQWkJ7+O4YYYYm/45RwmQ9h7f+Yl0umReL3/5iXS6kkZI/wVEQVBX/lgqCoiPArQ7WnHAFQ+0P//NExAgTEFo0f94AAEvLco+lrTApCCMHoXowNgmzBrDMObNewy9AyTB5B8MDsDQwPwGAYAKgFTVaU/U9x3Xq9Nn798bXo00WfZ/9P/s/1ej6Va8MNbUABIAmBgNGHpAm//NExA4REFYcAO/0QPTfJkcApgQIPiaPwuRmFKgg5+JhpzZigxZtFRU7lw5bOf/vV/T/379yv+1jLNxz1dRX0/9+6pVMdg9tfBbAwCgLjBIAUMJIJAwVgtjFLEVNC+GA//NExBwYAN5AAV4YAMVYa4xIgiDBAAoBgCJgNgGmAOAKpNu7L4fp6eNxuX04AIJw4t3DgAgq79cAEFXP3AAwJ6wQ4kOawQ5Q5wQ5R3DHKe7qUQgkgAFi0SRmtPD/mALx//NExA8VaUJ4UZuAALpfplQ1/j3IBjejlP+FYEQFsxySoWeLeJ8E7kTMWWj4pQWWT44Bz61/y+RQi5mThF1//My4XzpgXzv8oFxGLC//FRYXFRZaTEFNRTQuMKqqqqqq//NExAwAAANIAcAAAKqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq");
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var request = await listener.GetContextAsync().WaitAsync(stop.Token);
                    if (request.Request.Url!.AbsolutePath == "/large") request.Response.ContentLength64 = 2000;
                    else if (request.Request.Url.AbsolutePath == "/missing") request.Response.StatusCode = 404;
                    else { request.Response.ContentType = "application/octet-stream"; await request.Response.OutputStream.WriteAsync(mp3); }
                    request.Response.Close();
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var original = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "old", Channel = Channel.Group("g"),
                Sender = new User("alice"), Segments = [new AudioSegment(url)] };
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
            var cache = new ResourceCache(root, "cache", 1);
            var config = new ResourcesSection { MaxAudioBytes = 1024 };
            var collector = new ResourceCollector(bot, fetcher, cache, config);
            var current = original with { MessageId = "new", Segments = [new TextSegment("听听"),
                new AudioSegment("") { ResourceId = "voice-id", Transcript = "你好" }, new QuoteSegment("old"),
                new FileSegment(url) { FileName = "record.mp3" }] };
            var parts = await collector.CollectAsync(current);
            Check(parts.OfType<AudioPart>().Count() == 3 && parts.OfType<TextPart>().First().Text == "听听"
                && parts.OfType<TextPart>().Any(p => p.Text.Contains("引用原作者")), "Direct, resource-ID, quoted and file audio must be collected in place.");
            foreach (var file in new[] { new FileSegment(url) { FileName = "RECORD.MP3" },
                         new FileSegment(url + "song.mp3?download=1"),
                         new FileSegment("") { FileName = "song.mp3", ResourceId = "generic-file-id" } })
                Check((await collector.CollectAsync(original with { Segments = [file] })).Single() is AudioPart { Format: "mp3", Bytes: 672 },
                    "MP3 files must support uppercase names, URL filenames and generic resource-ID downloads.");
            fileApi = DispatchProxy.Create<IQFileApi, TestProxy>();
            var fileRequests = new List<(string Method, string[] Args)>();
            ((TestProxy)(object)fileApi).Call = (method, args) =>
            {
                fileRequests.Add((method.Name, args!.OfType<string>().ToArray()));
                return Task.FromResult(url);
            };
            var qqFile = new FileSegment("") { FileName = "song.mp3", ResourceId = "qq-file-id" };
            Check((await collector.CollectAsync(original with { Segments = [qqFile] })).Single() is AudioPart { Format: "mp3" },
                "QQ group MP3 file-ID downloads failed.");
            var privateMessage = original with { Channel = Channel.Direct("alice"), Segments = [qqFile],
                Raw = new QFriendMessage { PeerId = "alice", MessageId = "old", SenderId = "alice", Friend = new QFriend { UserId = "alice" },
                    Segments = [new QIncomingFile("qq-file-id", "song.mp3", mp3.Length) { FileHash = "private-hash" }] } };
            Check((await collector.CollectAsync(privateMessage)).Single() is AudioPart { Format: "mp3" }, "QQ private MP3 file-ID downloads failed.");
            Check(fileRequests[0].Method == "GetGroupFileDownloadUrlAsync" && fileRequests[0].Args.SequenceEqual(["g", "qq-file-id"])
                && fileRequests[1].Method == "GetPrivateFileDownloadUrlAsync" && fileRequests[1].Args.SequenceEqual(["alice", "qq-file-id", "private-hash"]),
                "QQ MP3 download requests must preserve the peer, file ID and private-file hash.");
            Console.WriteLine("PASS: Mp3FileDownloads (real MP3, URL and uppercase names, generic resource ID, QQ group/private IDs and private hash)");
            var collectQq = typeof(ResourceCollector).GetMethod("CollectQqSegmentsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var forwarded = await (Task<List<ChatPart>>)collectQq.Invoke(collector,
                [new QIncomingSegment[] { new QIncomingRecord("id", url) }, current, 1, CancellationToken.None])!;
            Check(forwarded.Single() is AudioPart, "Forwarded QQ records must retain audio.");
            var plugin = new AiChatPlugin();
            typeof(AiChatPlugin).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, new PluginConfig());
            var turn = new ChatTurn("user", parts, 1);
            var history = new[] { new ChatTurn("user", [forwarded.Single()], 0) };
            var descriptors = plugin.BuildVisionMessages("system", history, turn, false, supportsAudio: true);
            Check(descriptors.Sum(m => m.Segments.Count(s => s.Kind == SegmentKind.Audio)) == 3,
                "Only current-turn audio must be sent, even with vision disabled.");
            using (var upstream = new OpenAiClient(5, ""))
            {
                var handler = new StubHandler(_ => "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"听到了\"}}]}");
                var clients = (Dictionary<string, HttpClient>)typeof(OpenAiClient)
                    .GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(upstream)!;
                clients["https://example.invalid/v1"] = new HttpClient(handler);
                var model = new ModelEntry { Name = "gemini-2.5-flash", BaseUrl = "https://example.invalid/v1", ApiKey = "fixture" };
                var request = StreamingChatContent.CreateRequest(model.Name, descriptors);
                Check(await upstream.ChatAsync(new DefaultSection(), model, request) == "听到了"
                    && handler.Requests.Single().GetProperty("messages")[2].GetProperty("content").EnumerateArray()
                        .Count(s => s.GetProperty("type").GetString() == "input_audio") == 3,
                    "Actual chat.completions HTTP request must upload audio and return the model response.");
            }
            using (var content = new StreamingChatContent("gemini-2.5-flash", descriptors))
            using (var body = JsonDocument.Parse(await content.ReadAsStringAsync()))
            {
                var segments = body.RootElement.GetProperty("messages")[2].GetProperty("content").EnumerateArray().ToArray();
                var audio = segments.Where(s => s.GetProperty("type").GetString() == "input_audio").ToArray();
                Check(audio.Length == 3 && audio.All(s => s.GetProperty("input_audio").GetProperty("format").GetString() == "mp3"
                    && Convert.FromBase64String(s.GetProperty("input_audio").GetProperty("data").GetString()!).SequenceEqual(mp3)),
                    "Gemini input_audio must contain exact raw audio base64, without a data URL prefix.");
            }
            var inline = new ChatTurn("user", [new AudioPart(null, "mp3", mp3.Length, InlineBytes: mp3)], 2);
            using (var content = new StreamingChatContent("gemini-2.5-flash", plugin.BuildVisionMessages("s", [], inline, false, supportsAudio: true)))
                Check((await content.ReadAsStringAsync()).Contains(Convert.ToBase64String(mp3)), "Cache failure must still upload inline bytes.");
            Check(plugin.BuildVisionMessages("s", [], turn, true).SelectMany(m => m.Segments).All(s => s.Kind != SegmentKind.Audio),
                "Disabled audio must never enter a request.");
            var store = new ConversationStore(root, true);
            var key = new ConversationKey("test", ChatScene.Group, "g", "u");
            var state = await store.AcquireAsync(key);
            try
            {
                await store.AppendTurnsAsync(state, turn, new ChatTurn("assistant", [new TextPart("收到")], 2));
                Check(state.Turns[0].Parts.All(p => p is not AudioPart)
                    && state.Turns[0].Parts.OfType<TextPart>().Any(p => p.Text.Contains("平台转写：你好")), "History must drop audio payloads and retain the platform transcript.");
            }
            finally { store.Release(key); }
            foreach (var path in new[] { "large", "missing" })
            {
                var failed = await collector.CollectAsync(original with { Segments = [new AudioSegment(url + path) { Transcript = "兜底文本" }] });
                Check(failed.Single() is TextPart text && text.Text.Contains("读取失败") && text.Text.Contains("兜底文本"),
                    "Download errors and size limits must retain an explicit placeholder and transcript.");
            }
            Check(new ModelEntry { Name = "gemini-2.5-flash" }.AcceptsAudio
                && !new ModelEntry { Name = "gemini-2.5-flash", SupportsAudio = false }.AcceptsAudio
                && !new ModelEntry { Name = "other" }.AcceptsAudio
                && new ModelEntry { Name = "other", SupportsAudio = true }.AcceptsAudio, "Model audio defaults and overrides are incorrect.");
            Console.WriteLine("PASS: CollectAndUploadVoiceAsync (direct/resource ID/quote/forward/file, exact cached/inline upload, vision independence, history, errors, model overrides)");
        }
        finally
        {
            stop.Cancel(); await serving; listener.Stop(); Directory.Delete(root, true);
        }
    }
}
