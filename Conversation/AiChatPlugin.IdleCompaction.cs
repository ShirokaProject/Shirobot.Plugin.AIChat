using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin;

/// <summary>
/// 闲置压缩和归档清理。会话闲置一段时间后上游的前缀缓存基本已经过期，下一条消息无论如何都要按全价重发整段历史：
/// 趁这时把较长的历史压成摘要，不浪费缓存，下次请求也更小；活跃时就不容易碰到压缩阈值，避免在缓存正热时改写前缀。
/// </summary>
public sealed partial class AiChatPlugin
{
    internal Func<DateTimeOffset> IdleClock { get; set; } = () => DateTimeOffset.UtcNow;
    private DateOnly? _archivePrunedOn;

    /// <summary>每分钟检查一次：保存活动记录、压缩闲置会话（一次一个）、每天清理一次过期归档。</summary>
    private async Task RunIdleCompactionLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await RunIdleMaintenanceAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    BotLog.Warning($"[AiChat] 闲置压缩检查失败: {ex.Message}");
                }
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task RunIdleMaintenanceAsync(CancellationToken ct)
    {
        var history = _config.History;
        if (history.IdleCompactMinutes > 0)
        {
            foreach (var entry in _activity.TakeIdle(IdleClock(), TimeSpan.FromMinutes(history.IdleCompactMinutes)))
            {
                ct.ThrowIfCancellationRequested();
                var model = ResolveModel(entry.Model) ?? ResolveModel(_config.Default.Model);
                if (model is null)
                {
                    BotLog.Warning($"[AiChat] 闲置压缩找不到模型 {entry.Model}，跳过 {UsageSource(entry.Key)}。");
                    continue;
                }
                // 一次只压一个会话，不和聊天抢上游；同一会话已有压缩在跑时跳过。
                if (StartBackgroundCompaction(entry.Key, model, idle: true) is { } running)
                    await running.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        _activity.Save();

        var today = DateOnly.FromDateTime(IdleClock().LocalDateTime);
        if (history.ArchiveRetentionDays > 0 && _archivePrunedOn != today)
        {
            _archivePrunedOn = today;
            var removed = _conversations.PruneArchives(IdleClock() - TimeSpan.FromDays(history.ArchiveRetentionDays));
            if (removed > 0) BotLog.Info($"[AiChat] 已清理 {removed} 条超过 {history.ArchiveRetentionDays} 天的归档原文。");
        }
    }
}
