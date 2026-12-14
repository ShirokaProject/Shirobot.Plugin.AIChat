using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.Tools.Mcp;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

internal static class McpFilesChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aichat-mcp-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var listener = new HttpListener();
        var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
        var baseUrl = $"http://127.0.0.1:{port}/files";
        listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        using var stop = new CancellationTokenSource();
        byte[] uploaded = [];
        string? uploadedScope = null, uploadedTurn = null, uploadedName = null;
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=");
        var document = new byte[] { 0, 255, 128, 13, 10, 1 };
        var video = new byte[] { 0, 0, 0, 24 }.Concat("ftypisom"u8.ToArray()).Concat(new byte[32]).ToArray();
        using var wavBuffer = new MemoryStream();
        using (var writer = new BinaryWriter(wavBuffer, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8); writer.Write(356); writer.Write("WAVEfmt "u8); writer.Write(16);
            writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000);
            writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(320); writer.Write(new byte[320]);
        }
        var wav = wavBuffer.ToArray();
        var serving = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(stop.Token); } catch (OperationCanceledException) { break; }
                try
                {
                    if (context.Request.Url!.AbsolutePath.StartsWith("/attachment/", StringComparison.Ordinal))
                    {
                        var bytes = context.Request.Url.AbsolutePath.Split('/').Last() switch { "image" => png, "audio" => wav, "video" => video, _ => document };
                        context.Response.ContentType = "application/octet-stream";
                        await context.Response.OutputStream.WriteAsync(bytes);
                        continue;
                    }
                    if (context.Request.Headers["Authorization"] != "Bearer fixture") { context.Response.StatusCode = 401; continue; }
                    if (context.Request.HttpMethod == "POST")
                    {
                        using var buffer = new MemoryStream(); await context.Request.InputStream.CopyToAsync(buffer);
                        uploaded = buffer.ToArray(); uploadedScope = context.Request.Headers["X-AiChat-Scope"]; uploadedTurn = context.Request.Headers["X-AiChat-Turn"];
                        uploadedName = context.Request.QueryString["name"];
                        await context.Response.OutputStream.WriteAsync("{\"path\":\"input.csv\"}"u8.ToArray());
                    }
                    else if (context.Request.Headers["X-AiChat-Scope"] != uploadedScope || context.Request.Headers["X-AiChat-Turn"] != uploadedTurn)
                        context.Response.StatusCode = 404;
                    else if (context.Request.RawUrl!.EndsWith(new string('b', 32)))
                    { context.Response.ContentLength64 = McpFileBridge.MaxFileBytes + 1L; }
                    else
                    { context.Response.ContentType = "image/png"; context.Response.ContentLength64 = png.Length; await context.Response.OutputStream.WriteAsync(png); }
                }
                finally { context.Response.Close(); }
            }
        });
        try
        {
            var config = new McpSection { Enabled = true, Servers = [new McpServerEntry { Name = "python", FileTransferUrl = baseUrl, Headers = ["Authorization: Bearer fixture"] }] };
            var files = new DownloadedFiles(() => directory);
            using var bridge = new McpFileBridge(files, config, "conversation-a|user-a");
            await BinaryRoundTripAsync();
            await InlineMediaAsync();
            await ScopeAndSizeLimitsAsync();
            await AudioDeliveryAsync();
            await ChatAttachmentsAsync();

            async Task ChatAttachmentsAsync()
            {
                var url = $"http://127.0.0.1:{port}/attachment/";
                var original = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "old", Channel = Channel.Group("g"),
                    Sender = new User("alice"), Segments = [new FileSegment(url + "document") { FileName = "source.bin" }, new AudioSegment(url + "audio")] };
                var messageContext = DispatchProxy.Create<IMessageContext, TestProxy>();
                ((TestProxy)(object)messageContext).Call = (method, _) => method.Name == "GetMessageAsync"
                    ? Task.FromResult<MessageEvent?>(original) : throw new NotSupportedException(method.Name);
                var bot = DispatchProxy.Create<IBotContext, TestProxy>();
                ((TestProxy)(object)bot).Call = (method, _) => method.Name == "get_Message" ? messageContext : null;
                var attachments = new DownloadedFiles(() => directory);
                using var fetcher = new ResourceFetcher(5, 10000, 10000, "");
                var collector = new ResourceCollector(bot, fetcher, new ResourceCache(directory, "cache", 1), new ResourcesSection(), attachments);
                using var tool = new GetInputFilesTool(async (_, token) =>
                {
                    await collector.CollectAsync(original with { MessageId = "new", Segments = [new ImageSegment(url + "image"), new VideoSegment(url + "video"), new QuoteSegment("old")] }, token);
                    return JsonSerializer.Serialize(new { files = attachments.Catalog });
                });
                var result = await tool.ExecuteAsync("{}");
                Check(attachments.Catalog.Count == 4 && attachments.Catalog.All(file => result.Contains(file.file_id)), "Chat and quoted attachments did not become file_id handles.");
                foreach (var expected in new[] { png, video, document, wav })
                    Check(attachments.Catalog.Any(file => File.ReadAllBytes(attachments.Resolve(file.file_id).Path).SequenceEqual(expected)), "Attachment retrieval changed or lost original bytes.");
                Console.WriteLine("PASS: ChatAttachmentsAsync (get_input_files collects direct/quoted binary documents, images, audio and video as exact file_id bytes)");
            }

            async Task BinaryRoundTripAsync()
            {
                var input = await files.SaveAsync(Encoding.UTF8.GetBytes("x,y\n1,2"), "text/csv", "input.csv", default);
                var response = await bridge.UploadAsync("python", input.file_id, null, default);
                Check(response.Contains("input.csv") && uploaded.SequenceEqual(Encoding.UTF8.GetBytes("x,y\n1,2")) && uploadedName == "input.csv", "Upload changed file bytes or name.");
                var metadata = bridge.Metadata("python")!["aichat"]!;
                Check(uploadedScope == metadata["scope"]!.GetValue<string>() && uploadedTurn == metadata["turn"]!.GetValue<string>(), "Scope and turn must be injected by the host.");
                var result = await bridge.ImportResultAsync("python", Artifact(new string('a', 32)), default);
                var output = files.Catalog.Last();
                Check(output.mime == "image/png" && File.ReadAllBytes(files.Resolve(output.file_id).Path).SequenceEqual(png) && result.Contains(output.file_id), "MCP output did not become a real sendable file.");
                Check(!result.Contains(Convert.ToBase64String(png)) && !result.Contains(directory), "Tool text leaked bytes or a host path.");
                Check(bridge.TakeAttachments().Count == 1 && bridge.TakeAttachments().Count == 0, "Imported image must be attached once to the next model request.");
                using var send = new SendDownloadedFileTool(files, (file, image, _) => { Check(image && file.Info.file_id == output.file_id, "Wrong MCP output delivered."); return Task.FromResult("File sent successfully."); });
                Check(await send.ExecuteAsync(JsonSerializer.Serialize(new { file_id = output.file_id })) == "File sent successfully.", "MCP image could not be delivered.");
                Console.WriteLine("PASS: BinaryRoundTripAsync (chat file -> authenticated scoped upload -> MCP artifact -> model image/send_file)");
            }

            async Task InlineMediaAsync()
            {
                var inline = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) }) };
                var text = await bridge.ImportResultAsync("other-server", inline, default);
                Check(text.Contains("file_id") && !text.Contains(Convert.ToBase64String(png)), "Inline MCP image must be saved, not discarded or embedded in tool text.");
                var bytes = new byte[48]; "RIFF"u8.CopyTo(bytes); "WAVE"u8.CopyTo(bytes.AsSpan(8));
                var resource = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = "audio.wav", ["mimeType"] = "audio/wav", ["blob"] = Convert.ToBase64String(bytes) } }) };
                var audio = await bridge.ImportResultAsync("other-server", resource, default);
                Check(files.Catalog.Last().mime == "audio/wav" && !audio.Contains(Convert.ToBase64String(bytes)), "Embedded audio resource must retain actual bytes without text leakage.");
                Console.WriteLine("PASS: InlineMediaAsync (standard MCP image/audio resources become scoped files)");
            }

            async Task ScopeAndSizeLimitsAsync()
            {
                using var other = new McpFileBridge(files, config, "conversation-b|user-b");
                try { await other.ImportResultAsync("python", Artifact(new string('a', 32)), default); throw new Exception("Cross-scope artifact accepted."); }
                catch (ArgumentException ex) { Check(ex.Message.Contains("404"), "Wrong scope must fail at the transfer server."); }
                try { await bridge.ImportResultAsync("python", Artifact(new string('b', 32)), default); throw new Exception("Oversized artifact accepted."); }
                catch (ArgumentException ex) { Check(ex.Message.Contains("80 MiB"), "Declared oversize must be rejected before downloading."); }
                foreach (var id in new[] { "../../etc/passwd", "https://evil.invalid/" })
                {
                    try { await bridge.ImportResultAsync("python", Artifact(id), default); throw new Exception("Unsafe artifact ID accepted."); }
                    catch (ArgumentException) { }
                }
                try { await bridge.UploadAsync("python", "/etc/passwd", null, default); throw new Exception("Host path upload accepted."); }
                catch (ArgumentException) { }
                try { await bridge.ImportResultAsync("unconfigured", Artifact(new string('a', 32)), default); throw new Exception("Unconfigured transfer endpoint accepted."); }
                catch (ArgumentException) { }
                Console.WriteLine("PASS: ScopeAndSizeLimitsAsync (cross-conversation, path/URL injection, unconfigured endpoints, oversize)");
            }

            async Task AudioDeliveryAsync()
            {
                var audio = files.Catalog.Last(file => file.mime == "audio/wav"); var sends = 0;
                using var send = new SendDownloadedFileTool(files, (_, _, _) => throw new Exception("Audio must use voice delivery."), (entry, _) => { Check(entry.Info.file_id == audio.file_id, "Wrong audio sent."); sends++; return Task.FromResult("File sent successfully."); });
                var args = JsonSerializer.Serialize(new { file_id = audio.file_id, as_audio = true });
                Check(await send.ExecuteAsync(args) == "File sent successfully.", "Audio delivery failed."); await send.ExecuteAsync(args);
                Check(sends == 1, "Audio retry sent a duplicate.");
                var fake = await files.SaveAsync("not audio"u8.ToArray(), "audio/wav", "fake.wav", default);
                Check((await send.ExecuteAsync(JsonSerializer.Serialize(new { file_id = fake.file_id, as_audio = true }))).Contains("verified"), "Spoofed audio MIME must not allow voice upload.");
                Console.WriteLine("PASS: AudioDeliveryAsync (voice delivery, deduplication and MIME spoof rejection)");
            }
        }
        finally { stop.Cancel(); await serving; listener.Stop(); Directory.Delete(directory, true); }
    }

    public static async Task LiveSandboxAsync(string configPath)
    {
        var sandbox = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!;
        var url = "http://127.0.0.1:" + sandbox["port"]!.GetValue<int>();
        var config = new McpSection { Enabled = true, TimeoutSeconds = 330, Servers = [new McpServerEntry {
            Name = "python", Url = url + "/mcp", FileTransferUrl = url + "/files", AdminOnly = true,
            Headers = ["Authorization: Bearer " + sandbox["token"]!.GetValue<string>()], Exclusive = "off" }] };
        var directory = Path.Combine(Path.GetTempPath(), "aichat-sandbox-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var files = new DownloadedFiles(() => directory);
            using var bridge = new McpFileBridge(files, config, "live-verification|" + Guid.NewGuid().ToString("N"));
            await using var hub = new McpHub(config, "live-verification");
            await hub.Startup;
            Check(hub.Tools.Count == 6, "Sandbox did not advertise all six tools.");
            async Task<string> Call(string name, object arguments)
            {
                var entry = hub.Tools.Single(tool => tool.Tool.Name == name);
                using var tool = new McpChatTool(hub, entry.ToolName, entry.Server, entry.Tool, int.MaxValue, files: bridge);
                var result = await tool.ExecuteAsync(JsonSerializer.Serialize(arguments));
                Check(!result.StartsWith("MCP tool error:") && !result.StartsWith("MCP call failed:") && !result.StartsWith("MCP file transfer failed:"), result);
                return result;
            }
            try
            {
                var input = await files.SaveAsync("x,y\n1,2\n"u8.ToArray(), "text/csv", "input.csv", default);
                using var upload = new McpUploadFileTool(bridge, _ => null);
                var uploaded = await upload.ExecuteAsync(JsonSerializer.Serialize(new { server = "python", file_id = input.file_id }));
                Check(uploaded.Contains("input.csv"), "Upload tool failed: " + uploaded);
                var code = "from pathlib import Path\nimport wave\nassert Path('input.csv').read_text()=='x,y\\n1,2\\n'\nPath('output.csv').write_text('sum\\n3\\n')\n" +
                    "import base64\nPath('plot.png').write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII='))\n" +
                    "with wave.open('tone.wav','wb') as w:\n w.setnchannels(1);w.setsampwidth(2);w.setframerate(16000);w.writeframes(b'\\x00\\x00'*1600)\nprint('bridge-ok')";
                var execution = await Call("run_python", new { code });
                Check(execution.Contains("bridge-ok") && execution.Contains("\"exit_code\": 0"), "Python did not process uploaded input: " + execution);
                var delivered = new List<string>();
                using var send = new SendDownloadedFileTool(files,
                    (entry, image, _) => { Check(File.Exists(entry.Path), "Missing file bytes."); Check(image == (entry.Info.file_name == "plot.png"), "Wrong image delivery mode."); delivered.Add(entry.Info.file_name); return Task.FromResult("File sent successfully."); },
                    (entry, _) => { Check(File.ReadAllBytes(entry.Path).AsSpan(0, 4).SequenceEqual("RIFF"u8), "Invalid exported audio."); delivered.Add(entry.Info.file_name); return Task.FromResult("File sent successfully."); });
                foreach (var name in new[] { "output.csv", "plot.png", "tone.wav" })
                {
                    var result = await Call("export_file", new { path = name });
                    var file = files.Catalog.Last();
                    Check(file.file_name == name && result.Contains(file.file_id), "Export did not become an AIChat file_id.");
                    if (name == "output.csv") Check(await File.ReadAllTextAsync(files.Resolve(file.file_id).Path) == "sum\n3\n", "CSV bytes changed.");
                    Check(await send.ExecuteAsync(JsonSerializer.Serialize(new { file_id = file.file_id, as_audio = name == "tone.wav" })) == "File sent successfully.", "Delivery callback failed.");
                }
                Check(delivered.SequenceEqual(new[] { "output.csv", "plot.png", "tone.wav" }) && bridge.TakeAttachments().Count == 1, "File/image/audio delivery or model image attachment failed.");
                Console.WriteLine("PASS: LiveSandboxAsync (AIChat upload_mcp_file -> real MCP/Python -> CSV/image/audio export -> scoped file_id -> send_file callbacks and model image)");
            }
            finally { await Call("reset_task", new { }); }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static JsonObject Artifact(string id) => new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "resource_link", ["uri"] = "aichat-file://" + id, ["name"] = "output.png", ["mimeType"] = "image/png" }) };
}
