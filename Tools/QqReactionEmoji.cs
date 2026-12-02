namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>
/// QQ 支持的 Emoji 表情（来自 QQ NT 客户端 emoji-resource/face_config.json 的 emoji 部分，QCid 即十进制码点）。
/// 贴表情时 QQ 只认这些；不在表里的 Emoji（例如 ❤）会被拒绝。
/// </summary>
internal static class QqReactionEmoji
{
    /// <summary>QQ 表情面板里显示的 Emoji，列进提示词让模型从中选。</summary>
    internal const string Visible =
        "😊😌😚😓😰😝😁😜☺😍😔😄😏😒😳😘😭😱😂💪👊👍👏👎🙏👌👆👀🍜🍧🍞🍺🍻☕🍎🍓🍉🚬🌹🎉💝💣✨💨💦🔥💤💩💉📫🐎👧👦🐵🐷🐮🐔🐸👻🐛🐶🐳👢☀❔🔫💓🏪";

    /// <summary>面板里隐藏、但 QQ 仍然识别的 Emoji。</summary>
    private const string Hidden =
        "😉☝✌👈👉👇👃👄👂🍚🍝🍙🍣🎂🍔🍳🍟🍸🍊💊🎄🌴🎀🎈🐚💍👑🔔⭐🏆💰⚡👣♨🔑🔒✈🚄🚗🚤🚲🚀🚌⛵👩👨🐙💀🐤🐨🐠🐯👼🐧🐭👒👗💄👠🌂👜👙👕👟☁☔🌙⛄⭕❌❕☎📷📱📠💻🎥🎤💿♣🀄〽🎰🚥🚧🎸💈🛀🚽🏠⛪🏦🏥🏨🏧🚹🚺";

    private static readonly HashSet<int> Supported = (Visible + Hidden).EnumerateRunes().Select(rune => rune.Value).ToHashSet();

    /// <summary>QQ 贴表情用的 ID（十进制码点）；不是单个受支持的 Emoji 时返回 null。</summary>
    internal static string? ReactionId(string emoji) =>
        ConversationToolSet.SingleEmojiCodePoint(emoji) is { } codePoint && Supported.Contains(codePoint)
            ? codePoint.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
}
