using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;

namespace ShiroBot.AiChatPlugin;

public sealed partial class AiChatPlugin
{
    internal static TimeSpan SlowRequestReactionAfter = TimeSpan.FromSeconds(10);

    /// <summary>QQModel 群消息等待回复超过 10 秒时，在原消息上贴一次 373。</summary>
    private async Task ReactToSlowRequestAsync(MessageEvent message, PendingAiRequest pending, CancellationToken ct)
    {
        if (message.Channel.Type != ChannelType.Group || IsNudgeMessage(message) ||
            !string.Equals(message.Platform, "qq", StringComparison.OrdinalIgnoreCase)) return;
        IQGroupApi? qq = null;
        var reactionAttempted = false;
        try
        {
            qq = Context.GetAdapterExtension<IQGroupApi>();
            if (qq is null) return;
            await Task.Delay(SlowRequestReactionAfter, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (pending.ReplyStarted) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            // 添加接口超时或被取消时也可能已经生效，结束时仍尝试移除。
            reactionAttempted = true;
            await qq.SendMessageReactionAsync(message.Channel.Id, message.MessageId, "373", true, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 等待回复贴表情失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (reactionAttempted)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await qq!.SendMessageReactionAsync(message.Channel.Id, message.MessageId, "373", false, cleanup.Token)
                        .WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    BotLog.Warning($"[AiChat] 移除等待回复表情失败：{ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }
}
