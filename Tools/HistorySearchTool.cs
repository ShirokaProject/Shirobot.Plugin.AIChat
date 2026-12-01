using System.Globalization;
using System.Text;
using System.Text.Json;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>
/// 查询当前会话被压缩进摘要之前的原文（会话归档）。只读当前会话自己的归档，不接受会话或路径参数。
/// 结果追加在本轮请求末尾，不影响前缀缓存；工具定义始终相同。
/// </summary>
internal sealed class HistorySearchTool(ConversationStore store, ConversationKey key) : IReadOnlyChatTool
{
    internal const string Prompt = "较早的对话已压缩成历史摘要，原文保存在归档里。用户问到摘要里没有或说得不够具体的旧事（以前说过的话、具体数字、链接、谁说了什么）时，用 search_history 按关键词或日期查原话，不要凭印象编；最近的对话已在上下文里，不用查。";
    private const int MaxResults = 20;
    private const int DefaultResults = 8;
    private const int MaxOutputChars = 6000;

    public string SystemPrompt => Prompt;
    public int MaxCallsPerTurn => 5;
    public bool IsConcurrencySafe(string arguments) => true;

    public OpenAiTool Definition { get; } = new()
    {
        Function = new OpenAiToolFunction
        {
            Name = "search_history",
            Description = "Search the original messages of this conversation that were compacted into the history summary. Returns matching messages with time and speaker.",
            Parameters = new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    query = new { type = "string", description = "Keywords separated by spaces; messages containing all of them are returned first. Leave empty to list messages in the date range." },
                    since = new { type = "string", description = "Optional start date, yyyy-MM-dd or yyyy-MM-dd HH:mm (local time)." },
                    until = new { type = "string", description = "Optional end date, yyyy-MM-dd or yyyy-MM-dd HH:mm (local time, inclusive)." },
                    limit = new { type = "integer", minimum = 1, maximum = MaxResults, description = "Maximum messages to return, default 8." }
                }
            }
        }
    };

    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Task.FromResult("Arguments must be an object.");
        var query = String(root, "query") ?? "";
        var limit = root.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n)
            ? Math.Clamp(n, 1, MaxResults) : DefaultResults;
        if (!TryParseTime(String(root, "since"), endOfDay: false, out var since)) return Task.FromResult("since must be yyyy-MM-dd or yyyy-MM-dd HH:mm.");
        if (!TryParseTime(String(root, "until"), endOfDay: true, out var until)) return Task.FromResult("until must be yyyy-MM-dd or yyyy-MM-dd HH:mm.");
        var keywords = query.Split([' ', '　', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (keywords.Length == 0 && since is null && until is null) return Task.FromResult("Provide query keywords or a date range.");

        var archive = store.ReadArchive(key);
        if (archive.Count == 0) return Task.FromResult("归档是空的：这个会话还没有被压缩过的原文，所有对话都在上下文里。");
        var inRange = archive.Select((turn, index) => (Turn: turn, Index: index, Text: Transcript(turn)))
            .Where(item => item.Text.Length > 0
                && (since is null || item.Turn.Timestamp >= since.Value.ToUnixTimeMilliseconds())
                && (until is null || item.Turn.Timestamp <= until.Value.ToUnixTimeMilliseconds()))
            .ToList();

        var note = "";
        var matches = keywords.Length == 0 ? inRange
            : inRange.Where(item => keywords.All(word => item.Text.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count == 0 && keywords.Length > 1)
        {
            matches = inRange.Where(item => keywords.Any(word => item.Text.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
            if (matches.Count > 0) note = "没有同时包含全部关键词的消息，以下是包含其中任一关键词的结果。\n";
        }
        if (matches.Count == 0)
            return Task.FromResult($"归档里没有找到匹配的消息（归档共 {archive.Count} 条，最早 {Format(archive[0].Timestamp)}）。可以换个关键词或只按日期查。");

        // 结果多时取最近的几条，按时间顺序输出；用户消息附上紧接着的机器人回复。
        var picked = matches.TakeLast(limit).ToList();
        var output = new StringBuilder(note);
        output.Append($"找到 {matches.Count} 条，显示最近 {picked.Count} 条（原文，可能已过时）：\n");
        foreach (var item in picked)
        {
            var entry = new StringBuilder();
            entry.Append('[').Append(Format(item.Turn.Timestamp)).Append("] ")
                .Append(item.Turn.Role == "user" ? "用户消息: " : "你的回复: ").Append(Truncate(item.Text, 600)).Append('\n');
            if (item.Turn.Role == "user" && item.Index + 1 < archive.Count && archive[item.Index + 1].Role == "assistant"
                && !picked.Any(other => other.Index == item.Index + 1))
            {
                var reply = Transcript(archive[item.Index + 1]);
                if (reply.Length > 0) entry.Append("  ↳ 你的回复: ").Append(Truncate(reply, 300)).Append('\n');
            }
            if (output.Length + entry.Length > MaxOutputChars)
            {
                output.Append("（结果过长，其余省略；可以缩小日期范围或换更具体的关键词）\n");
                break;
            }
            output.Append(entry);
        }
        return Task.FromResult(output.ToString().TrimEnd());
    }

    /// <summary>消息的可检索文本：文字、图片和文件占位；去掉程序记录。</summary>
    internal static string Transcript(ChatTurn turn) => string.Join(" ", turn.Parts.Select(part => part switch
    {
        TextPart text when !ToolCallRecord.IsRecord(text.Text) => text.Text,
        ImagePart => "[图片]",
        FileTextPart file => $"[文件 {file.Name}: {Truncate(file.Excerpt, 300)}]",
        FileMetaPart file => $"[文件 {file.Name}]",
        _ => ""
    }).Where(text => text.Length > 0)).Trim();

    private static string Format(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim() : null;

    private static bool TryParseTime(string? text, bool endOfDay, out DateTimeOffset? value)
    {
        value = null;
        if (text is null) return true;
        string[] formats = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-MM-dd"];
        if (!DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)) return false;
        var local = new DateTimeOffset(parsed, TimeZoneInfo.Local.GetUtcOffset(parsed));
        // 只给日期时，until 包含当天全天。
        value = endOfDay && text.Length <= 10 ? local.AddDays(1).AddMilliseconds(-1) : local;
        return true;
    }

    public void Dispose() { }
}
