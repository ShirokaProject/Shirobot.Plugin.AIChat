using System.Security.Cryptography;
using System.Text;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin.Tools.Web;

internal sealed record TavilyKeyState(string Reason, DateTimeOffset? RetryAt);

/// <summary>失效和冷却状态独立于配置保存；磁盘仅记录 key 的 SHA-256，不保存密钥。</summary>
internal sealed class TavilyKeyPool
{
    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly Dictionary<string, TavilyKeyState> _states;
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    internal TavilyKeyPool(string? path = null)
    {
        _path = path;
        _states = [];
        if (path is null || !File.Exists(path)) return;
        try { _states = PluginJson.Deserialize<Dictionary<string, TavilyKeyState>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) { BotLog.Warning($"[AiChat][Tavily] 读取密钥状态失败：{ex.GetType().Name}"); }
    }

    private static string Fingerprint(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal bool IsAvailable(string key)
    {
        lock (_gate)
            return !_states.TryGetValue(Fingerprint(key), out var state) || state.RetryAt is { } retry && Clock() >= retry;
    }

    internal void MarkUnavailable(string key, int status, TimeSpan? retryAfter = null)
    {
        lock (_gate)
        {
            var fingerprint = Fingerprint(key);
            // 并发请求中，临时失败不能覆盖已经确认的认证失效。
            if (_states.TryGetValue(fingerprint, out var previous) && previous.RetryAt is null) return;
            var state = status switch
            {
                401 or 403 => new TavilyKeyState("invalid", null),
                402 or 432 or 433 => new TavilyKeyState("quota", Clock().AddDays(1)),
                _ => new TavilyKeyState("cooldown", Clock() + (retryAfter is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(1)))
            };
            // 不因较晚返回的并发失败缩短冷却。
            if (previous?.RetryAt is { } previousRetry && state.RetryAt is { } retry && previousRetry > retry)
                state = state with { RetryAt = previousRetry };
            _states[fingerprint] = state;
            Save();
        }
    }

    private void Save()
    {
        if (_path is null) return;
        var temporary = _path + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            using (var writer = new StreamWriter(stream)) writer.Write(PluginJson.Serialize(_states));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) { BotLog.Warning($"[AiChat][Tavily] 保存密钥状态失败：{ex.GetType().Name}"); }
    }
}
