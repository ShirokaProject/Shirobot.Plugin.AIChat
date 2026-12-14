using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Dashboard;
using ShiroBot.SDK.Plugin;

internal static class PlaygroundLiveChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    internal static async Task RunAsync(string[] args)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(args[1]));
        Check(!assembly.GetReferencedAssemblies().Any(name => name.Name!.Contains("AiChat", StringComparison.OrdinalIgnoreCase)), "Playground has an AIChat dependency.");
        var temporary = Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && temporary.StartsWith("/var/", StringComparison.Ordinal)) temporary = "/private" + temporary;
        var root = Path.Combine(temporary, "playground-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var subscriptions = new List<object>();
        var services = new LiveServices();
        var configValue = Activator.CreateInstance(assembly.GetType("ShiroBot.Plugin.Playground.PlaygroundConfig", true)!)!;
        void Setting(string key, object value) => configValue.GetType().GetProperty(key)!.SetValue(configValue, value);
        Setting("StoragePath", args[2]); Setting("DiskImagePath", args[3]); Setting("StatePath", Path.Combine(root, "state"));
        if (args.Length > 4) Setting("SandboxImage", args[4]);
        var config = DispatchProxy.Create<IConfigContext, TestProxy>();
        ((TestProxy)(object)config).Call = (method, _) => method.Name == "Load" ? configValue : throw new NotSupportedException(method.Name);
        var lifetime = DispatchProxy.Create<IPluginLifetime, TestProxy>();
        ((TestProxy)(object)lifetime).Call = (method, values) => method.Name switch {
            "Track" => Track(values![0]!), "SetInterval" => new Subscription(() => { }),
            "get_Stopping" => CancellationToken.None, _ => throw new NotSupportedException(method.Name) };
        object Track(object value) { subscriptions.Add(value); return value; }
        var dashboard = DispatchProxy.Create<IPluginDashboard, TestProxy>();
        ((TestProxy)(object)dashboard).Call = (method, _) => method.Name == "AddPage" ? new Subscription(() => { }) : throw new NotSupportedException(method.Name);
        var bot = DispatchProxy.Create<IBotContext, TestProxy>();
        ((TestProxy)(object)bot).Call = (method, _) => method.Name switch {
            "get_Config" => config, "get_Services" => services, "get_Lifetime" => lifetime, "get_Dashboard" => dashboard,
            "get_PluginDirectory" => root, "IsAdmin" => true, "CreateTempDirectory" => Temporary(),
            _ => throw new NotSupportedException(method.Name) };
        TemporaryDirectory Temporary() { var path = Path.Combine(root, "snapshot-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return new(path, DateTimeOffset.UtcNow.AddHours(1)); }
        var plugin = (PluginBase)Activator.CreateInstance(assembly.GetType("ShiroBot.Plugin.Playground.Plugin", true)!)!;
        var chat = new ChatToolContext("qq", "verification", "Group", "verification", "test", "alice", true, false, TurnId: Guid.NewGuid().ToString("N"));
        var registrations = new[] { "exec", "run", "reset" }.Select(name => new PluginToolEntry {
            ProviderId = "ShiroBot.Plugin.Playground", Service = "playground." + name, Name = "sandbox_" + name, AdminOnly = true }).ToArray();
        List<PluginChatTool> tools = [];
        try
        {
            await plugin.OnLoad(bot);
            var files = new DownloadedFiles(() => root);
            var input = await files.SaveAsync("x,y\n1,2\n"u8.ToArray(), "text/csv", "input.csv", default);
            var bridge = new PluginFileBridge(files, true);
            tools = PluginChatTool.Discover(bot, chat, new HashSet<string>(), registrations, bridge);
            Check(tools.Count == 3 && services.Find("").Count == 5, "Final DLL did not export the expected services.");
            async Task<string> Call(string name, object arguments)
            {
                var reply = await tools.Single(tool => tool.Definition.Function.Name == "sandbox_" + name).ExecuteAsync(JsonSerializer.Serialize(arguments));
                if (name == "reset") return reply;
                var value = JsonNode.Parse(reply.Split('\n')[0]) as JsonObject;
                var id = value?["command_id"]?.GetValue<string>();
                var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
                while (id is not null && value?["state"]?.GetValue<string>() is "queued" or "running" or "cancelling")
                {
                    Check(DateTimeOffset.UtcNow < deadline, "Background attachment command did not finish.");
                    reply = await tools.Single(tool => tool.Definition.Function.Name == "sandbox_exec").ExecuteAsync(JsonSerializer.Serialize(new { operation = "status", command_id = id, wait_ms = 10000 }));
                    value = JsonNode.Parse(reply.Split('\n')[0]) as JsonObject;
                }
                return reply;
            }
            var code = """
                from pathlib import Path
                import csv, wave, base64
                rows = list(csv.DictReader(Path('input.csv').open()))
                assert rows == [{'x':'1','y':'2'}]
                Path('.packages/reuse_probe.py').write_text('value = 42\n')
                Path('output.csv').write_text('sum\n'+str(sum(int(v) for v in rows[0].values()))+'\n')
                Path('plot.png').write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII='))
                with wave.open('tone.wav','wb') as w:
                    w.setnchannels(1); w.setsampwidth(2); w.setframerate(16000); w.writeframes(b'\x00\x00'*1600)
                print('bridge-ok')
                """;
            var result = await Call("run", new { code, file_ids = new[] { input.file_id }, output_files = new[] { "output.csv", "plot.png", "tone.wav" } });
            Check(result.Contains("bridge-ok") && files.Catalog.Count == 4 && !result.Contains(root), "Final DLL failed to process/import files: " + result);
            var delivered = new List<string>();
            using var send = new SendDownloadedFileTool(files,
                (entry, image, _) => {
                    var bytes = File.ReadAllBytes(entry.Path);
                    Check(image == (entry.Info.file_name == "plot.png"), "Wrong delivery mode.");
                    if (!image) Check(System.Text.Encoding.UTF8.GetString(bytes) == "sum\n3\n", "CSV output changed.");
                    else Check(bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Invalid PNG.");
                    delivered.Add(entry.Info.file_name); return Task.FromResult("sent"); },
                (entry, _) => { var bytes = File.ReadAllBytes(entry.Path); Check(bytes.Length == 3244 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8), "Invalid WAV output."); delivered.Add(entry.Info.file_name); return Task.FromResult("sent"); });
            foreach (var file in files.Catalog.Skip(1))
                Check(result.Contains(file.file_id) && await send.ExecuteAsync(JsonSerializer.Serialize(new { file_id = file.file_id, as_audio = file.file_name == "tone.wav" })) == "sent", "Output handle could not be delivered.");
            Check(delivered.SequenceEqual(new[] { "output.csv", "plot.png", "tone.wav" }) && tools.Sum(tool => tool.TakeAttachments().Count) == 1,
                "Incomplete file/image/audio round trip (completed images may arrive on the status-polling tool).");
            var shell = await Call("exec", new { command = "test -s input.csv && test -s tone.wav && node -e 'console.log(6*7)'", environment = "main" });
            Check(shell.Contains("42\\n"), "Shell did not share the task files: " + shell);
            var otherFiles = new PluginFileBridge(new DownloadedFiles(() => root), true);
            using var other = PluginChatTool.Discover(bot, chat with { TurnId = Guid.NewGuid().ToString("N") }, new HashSet<string>(), registrations, otherFiles).Single(tool => tool.Definition.Function.Name == "sandbox_run");
            Check((await other.ExecuteAsync(JsonSerializer.Serialize(new { code = "print(42)", file_ids = new[] { input.file_id } }))).Contains("附件选择"), "Another turn accepted the file handle.");
            var reusedReply = await other.ExecuteAsync(JsonSerializer.Serialize(new {
                code = "from pathlib import Path; import reuse_probe; assert reuse_probe.value == 42; assert Path('output.csv').read_text().splitlines() == ['sum', '3']; print('cross-message-reuse-ok')",
                wait_ms = 10000 }));
            var reused = JsonNode.Parse(reusedReply.Split('\n')[0])!;
            if (reused["state"]!.GetValue<string>() is "queued" or "running")
                reusedReply = await Call("exec", new { operation = "status", command_id = reused["command_id"]!.GetValue<string>(), wait_ms = 10000 });
            Check(reusedReply.Contains("cross-message-reuse-ok"), "New message lost retained files/packages: " + reusedReply);
            Check((await Call("reset", new { })).Contains("已保留"), "Reset did not complete.");
            var reset = await Call("run", new { code = "from pathlib import Path; assert not Path('input.csv').exists(); import sys; assert sys.prefix == '/permanent/envs/main'; print('reset-ok')", environment = "main" });
            Check(reset.Contains("reset-ok"), "Reset removed permanent environment or retained task files: " + reset);
            Console.WriteLine("PASS: PlaygroundLiveRoundTrip (CSV/PNG/WAV bridge, cross-message file/package reuse, turn-scoped attachment handles, reset preserves main)");
        }
        finally
        {
            var reset = tools.FirstOrDefault(tool => tool.Definition.Function.Name == "sandbox_reset");
            if (reset is not null) await reset.ExecuteAsync("{}");
            foreach (var tool in tools) tool.Dispose();
            await plugin.OnUnload();
            foreach (var subscription in subscriptions.AsEnumerable().Reverse())
                if (subscription is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else if (subscription is IDisposable disposable) disposable.Dispose();
            Directory.Delete(root, true);
        }
    }

    private sealed class LiveServices : IPluginServices
    {
        private readonly Dictionary<string, (PluginUtf8Handler Handler, byte[] Metadata)> _entries = [];
        public IDisposable ProvideUtf8(string name, PluginUtf8Handler handler, ReadOnlyMemory<byte> metadata = default)
        {
            _entries.Add(name, (handler, metadata.ToArray()));
            return new Subscription(() => _entries.Remove(name));
        }
        public IReadOnlyList<PluginServiceInfo> Find(string prefix) => _entries.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new PluginServiceInfo(pair.Key, "ShiroBot.Plugin.Playground", null) { MetadataUtf8 = pair.Value.Metadata }).ToArray();
        public Task<ReadOnlyMemory<byte>> CallUtf8Async(string name, ReadOnlyMemory<byte> request, CancellationToken cancellationToken = default) => _entries[name].Handler(request, cancellationToken);
    }
    private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }
}
