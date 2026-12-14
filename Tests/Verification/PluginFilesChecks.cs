using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.SDK.Plugin;

internal static class PluginFilesChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RoundTripAndIsolationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new DownloadedFiles(() => root);
            var source = "x,y\n1,2\n"u8.ToArray();
            var input = await files.SaveAsync(source, "text/csv", "input.csv", default);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=");
            var wav = new byte[48]; "RIFF"u8.CopyTo(wav); "WAVE"u8.CopyTo(wav.AsSpan(8));
            var csvPath = Path.Combine(root, "output.csv");
            var imagePath = Path.Combine(root, "plot.png");
            var audioPath = Path.Combine(root, "tone.wav");
            await File.WriteAllTextAsync(csvPath, "sum\n3\n");
            await File.WriteAllBytesAsync(imagePath, png);
            await File.WriteAllBytesAsync(audioPath, wav);
            var services = new FakePluginServices();
            var calls = 0;
            var turn = Guid.NewGuid().ToString("N");
            services.Add("playground.run", "Playground", new ChatToolInfo("Run Python."), request =>
            {
                calls++;
                var call = JsonNode.Parse(request)!;
                Check(call["context"]!["task_id"]!.GetValue<string>() == turn && call["context"]!["sender_id"]!.GetValue<string>() == "alice" &&
                    call["arguments"]!["file_ids"] is null, "Trusted task context changed or attachment handles leaked into business arguments.");
                var selected = call["context"]!["files"]!.AsArray().Single()!;
                Check(selected["file_id"]!.GetValue<string>() == input.file_id && selected["file_name"]!.GetValue<string>() == "input.csv" &&
                    File.ReadAllBytes(selected["local_path"]!.GetValue<string>()).SequenceEqual(source), "Selected input bytes changed across the contract.");
                return ShiroBot.SDK.Plugin.PluginJson.Serialize(new ChatToolResult("processed", Files: [
                    new(csvPath, "output.csv", "text/csv"), new(imagePath, "plot.png", "image/png"), new(audioPath, "tone.wav", "audio/wav") ]));
            });
            var metadata = JsonNode.Parse(services.Infos["playground.run"].Metadata)!.AsObject();
            metadata["protocol"] = "context-v1";
            services.Infos["playground.run"] = ("Playground", System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString()));
            var bot = DispatchProxy.Create<IBotContext, TestProxy>();
            ((TestProxy)(object)bot).Call = (method, _) => method.Name == "get_Services" ? services : throw new NotSupportedException(method.Name);
            var chat = new ChatToolContext("qq", "test", "Group", "g", "m", "alice", true, false, TurnId: turn);
            var bridge = new PluginFileBridge(files, true);
            PluginToolEntry registration = new() { ProviderId = "Playground", Service = "playground.run", Name = "python_run", AdminOnly = false };
            using var tool = PluginChatTool.Discover(bot, chat, new HashSet<string>(), [registration], bridge).Single();
            var result = await tool.ExecuteAsync(JsonSerializer.Serialize(new { file_ids = new[] { input.file_id, input.file_id } }));
            Check(calls == 1 && files.Catalog.Count == 4, "Input deduplication or output import failed.");
            foreach (var file in files.Catalog.Skip(1)) Check(result.Contains(file.file_id), "Output handle missing from tool result.");
            Check(!result.Contains(root) && !result.Contains(Convert.ToBase64String(png)), "Tool text exposed local paths or image bytes.");
            File.WriteAllText(csvPath, "changed after snapshot");
            Check(File.ReadAllText(files.Resolve(files.Catalog[1].file_id).Path) == "sum\n3\n", "Returned file was not copied into an independent snapshot.");
            Check(tool.TakeAttachments().Count == 1 && tool.TakeAttachments().Count == 0, "Model image must be returned exactly once.");
            var sent = new List<string>();
            using var send = new SendDownloadedFileTool(files,
                (entry, image, _) => { Check(image == (entry.Info.file_name == "plot.png"), "Wrong image sending mode."); sent.Add(entry.Info.file_name); return Task.FromResult("sent"); },
                (entry, _) => { Check(File.ReadAllBytes(entry.Path).SequenceEqual(wav), "Audio bytes changed."); sent.Add(entry.Info.file_name); return Task.FromResult("sent"); });
            foreach (var file in files.Catalog.Skip(1))
                Check(await send.ExecuteAsync(JsonSerializer.Serialize(new { file_id = file.file_id, as_audio = file.file_name == "tone.wav" })) == "sent", "Plugin output could not be delivered.");
            Check(sent.SequenceEqual(new[] { "output.csv", "plot.png", "tone.wav" }), "File/image/audio delivery was incomplete.");
            foreach (var invalid in new[] { "/etc/passwd", "file_unknown" })
                Check((await tool.ExecuteAsync(JsonSerializer.Serialize(new { file_ids = new[] { invalid } }))).Contains("附件选择"), "Invalid input reached the plugin.");
            var other = new PluginFileBridge(new DownloadedFiles(() => root), true);
            using var otherTool = PluginChatTool.Discover(bot, chat with { TurnId = Guid.NewGuid().ToString("N") }, new HashSet<string>(), [registration], other).Single();
            Check((await otherTool.ExecuteAsync(JsonSerializer.Serialize(new { file_ids = new[] { input.file_id } }))).Contains("附件选择") && calls == 1, "Another turn accepted this turn's file handle.");
            Console.WriteLine("PASS: RoundTripAndIsolationAsync (plugin JSON contract, exact binary files, snapshots, image/audio delivery, trusted task and cross-turn isolation)");
        }
        finally { Directory.Delete(root, true); }
    }
}
