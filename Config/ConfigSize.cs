namespace ShiroBot.AiChatPlugin.Config;

/// <summary>配置中的 MB 按 1024 × 1024 换算；运行时仍用字节检查大小。</summary>
internal static class ConfigSize
{
    internal const long BytesPerMb = 1024 * 1024;
    internal static decimal ToMb(long bytes) => bytes / (decimal)BytesPerMb;
    internal static long ToBytes(decimal mb) => checked((long)decimal.Round(mb * BytesPerMb, 0, MidpointRounding.AwayFromZero));
}
