namespace ShiroBot.AiChatPlugin.Config;

internal static class ConfigValues
{
    internal static string[] Split(string? value, StringComparer comparer) => (value ?? "")
        .Split([',', '，', ';', '；', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(comparer).ToArray();
}
