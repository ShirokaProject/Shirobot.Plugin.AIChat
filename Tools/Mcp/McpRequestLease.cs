using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin.Tools.Mcp;

/// <summary>
/// 一次聊天请求对独占 MCP 服务（浏览器等）的使用权。第一次调用时取得，请求结束时统一归还，
/// 一个多步浏览器任务中途不会被别的请求插进来操作同一个页面。
/// </summary>
internal sealed class McpRequestLease(McpHub hub, string owner, Func<string, Task>? notifyWaiting = null, TimeSpan? maxWait = null) : IDisposable
{
    internal static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, IDisposable> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _notified;
    private bool _disposed;

    /// <summary>本次请求是否已持有该服务的独占权（测试用）。</summary>
    public bool Holds(string server)
    {
        lock (_held) return _held.ContainsKey(server);
    }

    /// <summary>需要时取得独占权；返回 null 表示可以调用，否则是交给模型的说明（例如排队超时）。</summary>
    public async Task<string?> EnsureAsync(string server, CancellationToken ct)
    {
        if (!hub.IsExclusive(server)) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_held)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_held.ContainsKey(server)) return null;
            }

            if (hub.IsLeased(server) && !_notified && notifyWaiting is not null)
            {
                _notified = true;
                BotLog.Info($"[AiChat] MCP 服务 {server} 正被其他请求使用，排队等待。");
                try { await notifyWaiting($"{server} 正被其他任务使用，排队中，轮到后马上继续。").ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { BotLog.Warning($"[AiChat] 排队提示发送失败: {ex.Message}"); }
            }

            var lease = await hub.AcquireLeaseAsync(server, owner, maxWait ?? DefaultMaxWait, ct).ConfigureAwait(false);
            if (lease is null)
                return $"MCP service {server} is busy with another task and did not free up in time. Tell the user to try again later; do not claim the action was done.";
            lock (_held)
            {
                // 排队期间请求已经结束：立即归还，否则没人释放，服务会一直被锁住。
                if (!_disposed)
                {
                    _held[server] = lease;
                    return null;
                }
            }
            lease.Dispose();
            throw new OperationCanceledException("The request finished while waiting for the MCP service.");
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        List<IDisposable> held;
        lock (_held)
        {
            if (_disposed) return;
            _disposed = true;
            held = [.. _held.Values];
            _held.Clear();
        }
        foreach (var lease in held) lease.Dispose();
    }
}
