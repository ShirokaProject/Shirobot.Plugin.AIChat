using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Tools.Mcp;

/// <summary>
/// 浏览器这类有状态的 MCP 服务一次只给一个请求用：多步任务中途不被插入；换了使用者先清场；
/// 同一个人接着用保留页面；排队时提示用户；超时不卡死；请求结束一定归还。
/// </summary>
internal static class McpLeaseChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    /// <summary>假的浏览器 MCP：记录调用顺序，browser_tabs list 返回三个标签页。</summary>
    private sealed class FakeBrowser(string[] tools) : IMcpTransport
    {
        public List<string> Calls { get; } = [];
        public bool IsAlive => true;
        public Func<string, Task>? OnCall { get; set; }

        public async Task<JsonObject> SendRequestAsync(JsonObject request, CancellationToken ct)
        {
            var method = request["method"]!.GetValue<string>();
            JsonNode result = method switch
            {
                "initialize" => new JsonObject { ["protocolVersion"] = McpServerConnection.ProtocolVersion },
                "tools/list" => new JsonObject { ["tools"] = new JsonArray(tools.Select(name => (JsonNode)new JsonObject { ["name"] = name, ["inputSchema"] = new JsonObject() }).ToArray()) },
                _ => await CallAsync(request["params"]!, ct)
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result };
        }

        private async Task<JsonNode> CallAsync(JsonNode parameters, CancellationToken ct)
        {
            var name = parameters["name"]!.GetValue<string>();
            var args = parameters["arguments"]!.ToJsonString();
            lock (Calls) Calls.Add($"{name} {args}");
            if (OnCall is not null) await OnCall(name);
            var text = name == "browser_tabs" && args.Contains("list")
                ? "### Open tabs\n- 0: (current) [首页] (https://a.example)\n- 1: [登录] (https://b.example)\n- 2: [设置] (https://c.example)"
                : "ok";
            return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        }

        public Task SendNotificationAsync(JsonObject notification, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public static async Task RunAsync()
    {
        string[] browserTools = ["browser_navigate", "browser_click", "browser_tabs"];
        var browser = new FakeBrowser(browserTools);
        var files = new FakeBrowser(["read_text_file"]);
        var section = new McpSection
        {
            Enabled = true,
            Servers =
            [
                new McpServerEntry { Name = "cloak", Command = "x" },
                new McpServerEntry { Name = "fs", Command = "x" },
                new McpServerEntry { Name = "forced", Command = "x", Exclusive = "on" }
            ]
        };
        var forced = new FakeBrowser(["read_text_file"]);
        await using var hub = new McpHub(section, "1.0.0", entry => entry.Name switch { "cloak" => browser, "fs" => files, _ => forced });
        await hub.Startup;
        Check(hub.IsExclusive("cloak") && !hub.IsExclusive("fs") && hub.IsExclusive("forced"),
            "auto must treat browser_ servers as exclusive; other servers follow their setting.");

        McpChatTool Tool(McpRequestLease lease, string server, string name) =>
            new(hub, McpHub.ToolName(server, name), server, new McpToolInfo(name, "", new JsonObject()), int.MaxValue, lease);

        // 1. A 的多步任务进行中，B 要用浏览器必须排队，并收到排队提示；A 的步骤不被打断。
        var waitingNotes = new List<string>();
        var leaseA = new McpRequestLease(hub, "group1|alice");
        await Tool(leaseA, "cloak", "browser_navigate").ExecuteAsync("""{"url":"https://a.example"}""");
        var leaseB = new McpRequestLease(hub, "group1|bob", note => { waitingNotes.Add(note); return Task.CompletedTask; });
        var bobStep = Tool(leaseB, "cloak", "browser_click").ExecuteAsync("""{"ref":"b"}""");
        await Task.Delay(200);
        Check(!bobStep.IsCompleted && waitingNotes.Count == 1 && waitingNotes[0].Contains("排队"),
            "Another request must wait for the browser and be told it is queued.");
        await Tool(leaseA, "cloak", "browser_click").ExecuteAsync("""{"ref":"a2"}""");
        // 不独占的服务不受影响，B 可以照常使用。
        var fsResult = await Tool(leaseB, "fs", "read_text_file").ExecuteAsync("{}").WaitAsync(TimeSpan.FromSeconds(5));
        Check(fsResult == "ok", "Non-exclusive services must not wait for the browser.");

        // 2. A 结束后 B 拿到浏览器：换了使用者，先关掉多余标签页、回到空白页，再执行 B 的操作。
        leaseA.Dispose();
        Check(await bobStep.WaitAsync(TimeSpan.FromSeconds(5)) == "ok", "The queued request must proceed once the browser is free.");
        var calls = browser.Calls.ToList();
        var aDone = calls.FindIndex(c => c.Contains("a2"));
        var bClick = calls.FindIndex(c => c.Contains("\"b\""));
        var reset = calls.Skip(aDone + 1).Take(bClick - aDone - 1).ToList();
        Check(reset.SequenceEqual([
                "browser_tabs {\"action\":\"list\"}",
                "browser_tabs {\"action\":\"close\",\"index\":2}",
                "browser_tabs {\"action\":\"close\",\"index\":1}",
                "browser_navigate {\"url\":\"about:blank\"}"]),
            $"A new user must start from a clean browser. Got: {string.Join(" | ", reset)}");
        leaseB.Dispose();

        // 3. 同一个人、同一会话接着用：保留页面，不清场。
        var before = browser.Calls.Count;
        using (var again = new McpRequestLease(hub, "group1|bob"))
            await Tool(again, "cloak", "browser_click").ExecuteAsync("""{"ref":"next"}""");
        Check(browser.Calls.Skip(before).SequenceEqual(["browser_click {\"ref\":\"next\"}"]),
            "The same user continuing in the same conversation must keep the page.");

        // 4. 排队超时：不卡死，交给模型说明。
        var holder = new McpRequestLease(hub, "group2|carol");
        await Tool(holder, "cloak", "browser_click").ExecuteAsync("{}");
        using (var impatient = new McpRequestLease(hub, "group2|dave", maxWait: TimeSpan.FromMilliseconds(100)))
        {
            var busy = await Tool(impatient, "cloak", "browser_click").ExecuteAsync("{}");
            Check(busy.Contains("busy") && !impatient.Holds("cloak"), "Waiting too long must return a busy note instead of blocking.");
        }

        // 5. 排队期间请求结束：拿到的独占权必须立即归还，不能把浏览器锁死。
        var abandoned = new McpRequestLease(hub, "group3|erin");
        var pendingStep = Tool(abandoned, "cloak", "browser_click").ExecuteAsync("{}");
        await Task.Delay(100);
        abandoned.Dispose();
        holder.Dispose();
        try { await pendingStep.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
        using (var next = new McpRequestLease(hub, "group3|frank", maxWait: TimeSpan.FromSeconds(2)))
            Check(await Tool(next, "cloak", "browser_click").ExecuteAsync("{}") == "ok",
                "A lease obtained after its request ended must be released immediately so the next request can use the browser.");
        Check(!hub.IsLeased("cloak"), "All leases must be returned at the end.");

        Console.WriteLine("PASS: MCP browser leases: queued with notice, multi-step not interleaved, reset on new user, kept for same user, timeout, no leak");
    }
}
