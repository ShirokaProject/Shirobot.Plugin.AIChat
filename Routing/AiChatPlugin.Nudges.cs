using System.Collections.Concurrent;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;

namespace ShiroBot.AiChatPlugin;

public sealed partial class AiChatPlugin
{
    /// <summary>戳一戳没有真实消息，用这个前缀生成唯一的消息 ID；引用回复、表情回应和拉取历史时据此跳过。</summary>
    internal const string NudgeMessagePrefix = "nudge:";

    internal static bool IsNudgeMessage(MessageEvent message) =>
        message.MessageId.StartsWith(NudgeMessagePrefix, StringComparison.Ordinal);

    /// <summary>同一个人在同一会话里连续戳，这段时间内只回应第一次。</summary>
    internal static TimeSpan NudgeCooldown = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<(string Instance, string Channel, string User), DateTimeOffset> _lastNudges = new();

    /// <summary>
    /// 别人戳机器人时，把这次戳一戳当成对方发来的一条消息，走正常的聊天流程：
    /// 带上会话历史和群聊上下文、可以用工具（包括 poke_user 戳回去），回复也写进历史。
    /// </summary>
    private async Task HandleQqNudgeAsync(PlatformEvent evt)
    {
        if (!_config.Behaviour.ReplyToNudge ||
            !string.Equals(evt.Platform, "qq", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(evt.InstanceId))
            return;

        var selfId = (evt.Raw as QEventPayload)?.SelfId ?? evt.SelfId;
        var (channel, senderId, time, action, suffix, eventId) = evt.Raw switch
        {
            QGroupNudge group when !string.IsNullOrWhiteSpace(selfId) && group.ReceiverId == selfId &&
                !string.IsNullOrWhiteSpace(group.SenderId) && group.SenderId != selfId =>
                (Channel.Group(group.GroupId), group.SenderId, group.Time, group.DisplayAction, group.DisplaySuffix, group.EventId),
            QFriendNudge { IsSelfReceive: true, IsSelfSend: false } friend when friend.UserId != selfId =>
                (Channel.Direct(friend.UserId), friend.UserId, friend.Time, friend.DisplayAction, friend.DisplaySuffix, friend.EventId),
            _ => default
        };
        if (channel is null || string.IsNullOrWhiteSpace(channel.Id) || string.IsNullOrWhiteSpace(senderId)) return;

        var now = DateTimeOffset.UtcNow;
        var throttle = (evt.InstanceId, channel.Id, senderId);
        if (_lastNudges.TryGetValue(throttle, out var last) && now - last < NudgeCooldown) return;
        _lastNudges[throttle] = now;
        if (_lastNudges.Count > 4096)
            foreach (var stale in _lastNudges.Where(pair => now - pair.Value >= NudgeCooldown).Select(pair => pair.Key).ToArray())
                _lastNudges.TryRemove(stale, out _);

        var ct = Context.Lifetime.Stopping;
        try
        {
            using var scope = Context.UseInstance(evt.InstanceId);
            var isGroup = channel.Type == ChannelType.Group;
            Member? member = null;
            string? name = null;
            try
            {
                if (isGroup) member = await Context.Channel.GetMemberAsync(channel.Id, senderId, ct).ConfigureAwait(false);
                else name = (await Context.User.GetUserAsync(senderId, ct).ConfigureAwait(false))?.Name;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { BotLog.Info($"[AiChat] 戳一戳：读取对方名片失败，使用 QQ 号：{ex.GetType().Name}"); }

            // QQ 自定义的戳一戳文案（如“拍了拍”“的脑袋”）照原样告诉模型。
            var verb = string.IsNullOrWhiteSpace(action) ? "戳了戳" : action.Trim();
            var text = $"[戳一戳：对方{verb}你{suffix?.Trim()}，没有发文字。像被人戳了一下那样结合上下文自然回应；想戳回去可以调用 poke_user。]";
            var message = new MessageEvent
            {
                Platform = evt.Platform, InstanceId = evt.InstanceId, SelfId = selfId ?? "",
                MessageId = NudgeMessagePrefix + (string.IsNullOrWhiteSpace(eventId) ? Guid.NewGuid().ToString("N") : eventId),
                Channel = channel,
                Sender = new User(senderId) { Name = member?.DisplayName ?? name },
                Member = member,
                Segments = [new TextSegment(text)],
                Timestamp = time == default ? now : time
            };
            var key = ResolveConversationKey(isGroup ? ChatScene.Group : ChatScene.Friend, channel.Id, senderId);
            BotLog.Info($"[AiChat] 收到戳一戳：{(isGroup ? "群 " + channel.Id : "私聊")} {senderId}");
            await ProcessAiAsync(message, key, prefixToStrip: null, isGroup, invokedByMention: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 戳一戳回复失败: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
