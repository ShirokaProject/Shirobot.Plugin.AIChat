using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Tools.Web;
using Tomlyn;

internal static class TavilyKeyChecks
{
    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    private static HttpResponseMessage Response(int status) => new((HttpStatusCode)status)
    {
        Content = new StringContent(status == 200 ? """{"results":[{"title":"found","url":"https://example.com","content":"answer"}]}""" : "failure")
    };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    public static async Task RunAsync()
    {
        await InvalidKeysPersistAcrossClientsAsync();
        await CooldownsExpireAsync();
        await ValidationAndCancellationDoNotDisableKeysAsync();
        var options = new TomlSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var config = TomlSerializer.Deserialize<PluginConfig>("""
            [default]
            fallback_model = "first,second"
            [tool_use.tavily]
            api_key = "one,two"
            """, options)!;
        var restored = TomlSerializer.Deserialize<PluginConfig>(TomlSerializer.Serialize(config, options), options)!;
        Check(restored.Default.FallbackModels.SequenceEqual(["first", "second"]) && restored.ToolUse.Tavily.ApiKeys.SequenceEqual(["one", "two"]),
            "Multi-value strings must survive the existing TOML format and keep single-value compatibility.");
        Console.WriteLine("PASS: multiple Tavily keys fail over, persist invalid fingerprints, respect rate/quota/server cooldowns, preserve cancellation and config compatibility");
    }

    private static async Task InvalidKeysPersistAcrossClientsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-tavily-keys-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "state.json");
        var config = new TavilySection { ApiKey = [" bad-one", "bad-one", "bad-two", " good-key "], SearchDepth = "advanced" };
        var calls = new List<string>();
        Handler Transport() => new(async (request, ct) =>
        {
            var key = request.Headers.Authorization!.Parameter!;
            calls.Add(key);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(body.RootElement.GetProperty("query").GetString() == "cats" && body.RootElement.GetProperty("include_images").GetBoolean() &&
                body.RootElement.GetProperty("search_depth").GetString() == "advanced", "Key failover must preserve the original search request.");
            return Response(key == "bad-one" ? 401 : key == "bad-two" ? 403 : 200);
        });
        try
        {
            var pool = new TavilyKeyPool(path);
            using (var client = new TavilySearchClient(config, "", Transport(), pool))
            {
                Check((await client.SearchAsync("cats", default, true)).Contains("Summary: answer"), "Valid key must produce the search result in the same call.");
                await client.SearchAsync("cats", default, true);
            }
            using (var reloaded = new TavilySearchClient(config, "", Transport(), pool)) await reloaded.SearchAsync("cats", default, true);
            using (var restarted = new TavilySearchClient(config, "", Transport(), new TavilyKeyPool(path))) await restarted.SearchAsync("cats", default, true);
            Check(calls.SequenceEqual(["bad-one", "bad-two", "good-key", "good-key", "good-key", "good-key"]),
                "Invalid keys must be tried once and skipped on later searches, client rebuilds and process restarts.");
            var saved = File.ReadAllText(path);
            Check(!saved.Contains("bad-one") && !saved.Contains("bad-two") && !saved.Contains("good-key") && saved.Contains("invalid"),
                "State must persist invalid markers without raw API keys.");
            calls.Clear();
            using var unavailable = new TavilySearchClient(new() { ApiKey = ["bad-one", "bad-two"] }, "", Transport(), new TavilyKeyPool(path));
            Check((await unavailable.SearchAsync("cats", default, true)).Contains("Do not retry immediately") && calls.Count == 0,
                "All-invalid configurations must return a bounded error without touching the network.");
            var replacementPool = new TavilyKeyPool(path);
            Check(replacementPool.IsAvailable("replacement-key"), "Replacing an invalid credential must allow the new credential.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task CooldownsExpireAsync()
    {
        foreach (var status in new[] { 402, 429, 432, 433, 434, 503 })
        {
            var now = DateTimeOffset.Parse("2026-12-17T00:00:00Z");
            var pool = new TavilyKeyPool { Clock = () => now };
            var calls = new List<string>();
            var first = true;
            using var client = new TavilySearchClient(new() { ApiKey = ["limited", "healthy"] }, "", new Handler((request, _) =>
            {
                var key = request.Headers.Authorization!.Parameter!;
                calls.Add(key);
                var response = Response(key == "limited" && first ? status : 200);
                if (key == "limited") first = false;
                if (status == 429) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
                return Task.FromResult(response);
            }), pool);
            await client.SearchAsync("query", default);
            now = now.AddSeconds(30);
            await client.SearchAsync("query", default);
            Check(calls.SequenceEqual(["limited", "healthy", "healthy"]), $"HTTP {status} must fail over and skip the cooled-down key on the next request.");
            var duration = status is 402 or 432 or 433 ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(status == 429 ? 2 : 1);
            now = now.Add(duration - TimeSpan.FromSeconds(31));
            Check(!pool.IsAvailable("limited"), $"HTTP {status} cooldown must last for its full duration, including Retry-After.");
            now = now.AddSeconds(1);
            await client.SearchAsync("query", default);
            Check(calls[^1] == "limited", $"HTTP {status} must allow a key to recover after its cooldown.");
        }
        var time = DateTimeOffset.Parse("2026-12-17T00:00:00Z");
        var invalid = new TavilyKeyPool { Clock = () => time };
        invalid.MarkUnavailable("bad", 401);
        invalid.MarkUnavailable("bad", 429);
        time = time.AddYears(1);
        Check(!invalid.IsAvailable("bad"), "Concurrent transient errors must never overwrite a permanent invalid marker.");
    }

    private static async Task ValidationAndCancellationDoNotDisableKeysAsync()
    {
        foreach (var status in new[] { 400, 422 })
        {
            var pool = new TavilyKeyPool();
            var calls = 0;
            using var client = new TavilySearchClient(new() { ApiKey = ["first", "second"] }, "", new Handler((_, _) =>
            { calls++; return Task.FromResult(Response(status)); }), pool);
            await client.SearchAsync("query", default);
            await client.SearchAsync("query", default);
            Check(calls == 2 && pool.IsAvailable("first"), "Invalid requests must not disable credentials or run through the whole key list.");
        }
        var cancellationPool = new TavilyKeyPool();
        using var stop = new CancellationTokenSource();
        using var canceledClient = new TavilySearchClient(new() { ApiKey = ["first", "second"] }, "", new Handler((_, _) =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        }), cancellationPool);
        try { await canceledClient.SearchAsync("query", stop.Token); throw new Exception("Cancellation must propagate."); }
        catch (OperationCanceledException) { Check(cancellationPool.IsAvailable("first"), "Cancellation must not invalidate a key."); }
    }
}
