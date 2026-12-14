using System.Buffers;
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
internal sealed class HistorySearchTool(ConversationStore store, ConversationKey key, int maxResults = 30, int maxChars = 20000) : IReadOnlyChatTool
{
    internal const string Prompt = "较早的对话已压缩成历史摘要，原文保存在归档里。用户问到摘要里没有或说得不够具体的旧事（以前说过的话、具体数字、链接、谁说了什么）时，用 search_history 按关键词或日期查原话，不要凭印象编；最近的对话已在上下文里，不用查。";
    private const int SchemaMaxResults = 200;
    private const int UserMessageChars = 1500;
    private const int ReplyChars = 800;
    private readonly int _maxResults = Math.Clamp(maxResults, 1, SchemaMaxResults);
    private readonly int _maxChars = Math.Max(2000, maxChars);

    public string SystemPrompt => Prompt;
    public int MaxCallsPerTurn => 5;
    public bool IsConcurrencySafe(string arguments) => true;

    // 上限来自插件设置，但不写进工具定义：定义保持不变，前缀缓存不受设置影响。
    public OpenAiTool Definition { get; } = new()
    {
        Function = new OpenAiToolFunction
        {
            Name = "search_history",
            Description = "Search the original messages of this conversation that were compacted into the history summary. Returns matching messages with time and speaker, most recent matches first-limited and shown in time order.",
            Parameters = new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    query = new { type = "string", description = "Keywords separated by spaces; messages containing all of them are returned first. Leave empty to list messages in the date range." },
                    since = new { type = "string", description = "Optional start date, yyyy-MM-dd or yyyy-MM-dd HH:mm (local time)." },
                    until = new { type = "string", description = "Optional end date, yyyy-MM-dd or yyyy-MM-dd HH:mm (local time, inclusive)." },
                    limit = new { type = "integer", minimum = 1, maximum = SchemaMaxResults, description = "Optional maximum number of messages; defaults to the plugin's configured maximum." }
                }
            }
        }
    };

    internal sealed class Hit(long index, ChatTurn turn, string text)
    {
        public long Index { get; } = index;
        public ChatTurn Turn { get; } = turn;
        public string Text { get; } = text;
        public string? Reply { get; set; }
    }

    /// <summary>检索结果：命中总数、显示的最近几条（按时间顺序）、是否退回到“任一关键词”。</summary>
    internal sealed record SearchResult(long Lines, long? Earliest, long Total, IReadOnlyList<Hit> Picked, bool AnyKeyword);

    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Task.FromResult("Arguments must be an object.");
        var query = String(root, "query") ?? "";
        var limit = root.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n)
            ? Math.Clamp(n, 1, _maxResults) : _maxResults;
        if (!TryParseTime(String(root, "since"), endOfDay: false, out var since)) return Task.FromResult("since must be yyyy-MM-dd or yyyy-MM-dd HH:mm.");
        if (!TryParseTime(String(root, "until"), endOfDay: true, out var until)) return Task.FromResult("until must be yyyy-MM-dd or yyyy-MM-dd HH:mm.");
        var keywords = SplitKeywords(query);
        if (keywords.Length == 0 && since is null && until is null) return Task.FromResult("Provide query keywords or a date range.");

        var result = Search(keywords, since, until, limit, ct);
        if (result.Lines == 0) return Task.FromResult("归档是空的：这个会话还没有被压缩过的原文，所有对话都在上下文里。");
        if (result.Total == 0)
            return Task.FromResult($"归档里没有找到匹配的消息（归档共 {result.Lines} 条{(result.Earliest is { } e ? "，最早 " + Format(e) : "")}）。可以换个关键词或只按日期查。");

        var output = new StringBuilder(result.AnyKeyword ? "没有同时包含全部关键词的消息，以下是包含其中任一关键词的结果。\n" : "");
        output.Append($"找到 {result.Total} 条，显示最近 {result.Picked.Count} 条（原文，可能已过时）：\n");
        var pickedIndexes = result.Picked.Select(item => item.Index).ToHashSet();
        foreach (var item in result.Picked)
        {
            var entry = new StringBuilder();
            entry.Append('[').Append(Format(item.Turn.Timestamp)).Append("] ")
                .Append(item.Turn.Role == "user" ? "用户消息: " : "你的回复: ").Append(Truncate(item.Text, UserMessageChars)).Append('\n');
            if (item.Reply is { } reply && !pickedIndexes.Contains(item.Index + 1))
                entry.Append("  ↳ 你的回复: ").Append(Truncate(reply, ReplyChars)).Append('\n');
            if (output.Length + entry.Length > _maxChars)
            {
                output.Append("（结果过长，其余省略；可以缩小日期范围或换更具体的关键词）\n");
                break;
            }
            output.Append(entry);
        }
        return Task.FromResult(output.ToString().TrimEnd());
    }

    internal static string[] SplitKeywords(string query) =>
        query.Split([' ', '\u3000', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// 逐行扫描归档，只保留最近的 limit 条命中。时间直接从原始字节里取；关键词先按落盘的 JSON 转义写法在字节上粗筛
    /// （不区分 ASCII 大小写），只有可能命中的行才解析成消息再精确比对。内存只和结果条数有关，与归档大小无关。
    /// 匹配规则与逐条解析完全相同：粗筛只会多放行、不会漏掉；不能可靠粗筛的关键词直接逐条比对。
    /// </summary>
    internal SearchResult Search(string[] keywords, DateTimeOffset? since, DateTimeOffset? until, int limit, CancellationToken ct = default)
    {
        var sinceMs = since?.ToUnixTimeMilliseconds() ?? long.MinValue;
        var untilMs = until?.ToUnixTimeMilliseconds() ?? long.MaxValue;
        // 原关键词没有英文字母时，转义写法（\uXXXX，十六进制大写）与落盘逐字节相同，直接在原始行上找；
        // 有英文字母时才需要不区分大小写，把行转成小写后再找。
        var patterns = keywords.Length == 0 || keywords.Any(word => !CanPrefilter(word))
            ? null
            : keywords.Select(word => word.Any(char.IsAsciiLetter)
                ? new Pattern(Encoding.ASCII.GetBytes(store.EscapeForArchive(word).ToLowerInvariant()), IgnoreCase: true)
                : new Pattern(Encoding.ASCII.GetBytes(store.EscapeForArchive(word)), IgnoreCase: false)).ToArray();
        var lower = patterns?.Any(pattern => pattern.IgnoreCase) == true ? ConversationStore.RentBuffer(4096) : null;

        var all = new Queue<Hit>();
        var any = new Queue<Hit>();
        long allCount = 0, anyCount = 0;
        long? earliest = null;
        Hit? awaitingReply = null;
        try
        {
            var lines = store.ScanArchive(key, (line, index) =>
            {
                var timestamp = ConversationStore.ArchiveLineTimestamp(line);
                if (timestamp is { } first && (earliest is null || first < earliest)) earliest = first;
                if (awaitingReply is not null)
                {
                    if (store.ParseArchiveLine(line) is { Role: "assistant" } reply)
                    {
                        var text = Transcript(reply);
                        if (text.Length > 0) awaitingReply.Reply = text;
                    }
                    awaitingReply = null;
                }
                if (timestamp is { } at && (at < sinceMs || at > untilMs)) return;
                if (patterns is not null && !ContainsAny(line, patterns, ref lower)) return;
                if (store.ParseArchiveLine(line) is not { } turn) return;
                var content = Transcript(turn);
                if (content.Length == 0) return;

                Hit hit;
                if (keywords.All(word => content.Contains(word, StringComparison.OrdinalIgnoreCase)))
                {
                    allCount++;
                    Keep(all, hit = new Hit(index, turn, content), limit);
                }
                else if (keywords.Length > 1 && keywords.Any(word => content.Contains(word, StringComparison.OrdinalIgnoreCase)))
                {
                    anyCount++;
                    if (allCount > 0) return;
                    Keep(any, hit = new Hit(index, turn, content), limit);
                }
                else return;
                if (turn.Role == "user") awaitingReply = hit;
            }, ct);
            return allCount == 0 && anyCount > 0
                ? new SearchResult(lines, earliest, anyCount, any.ToList(), AnyKeyword: true)
                : new SearchResult(lines, earliest, allCount, all.ToList(), AnyKeyword: false);
        }
        finally
        {
            if (lower is not null) ConversationStore.ReturnBuffer(lower);
        }
    }

    /// <summary>
    /// 能否在原始行上粗筛：关键词可能出现在程序合成的文字里（[图片]、[文件 名称: …]）时不能，
    /// 含有大小写变体的非 ASCII 字母时也不能（落盘的转义写法区分大小写）。这些情况改为逐条解析比对。
    /// </summary>
    internal static bool CanPrefilter(string keyword)
    {
        if ("[图片]".Contains(keyword, StringComparison.OrdinalIgnoreCase) || "[文件 ".Contains(keyword, StringComparison.OrdinalIgnoreCase)) return false;
        if (keyword.AsSpan().IndexOfAny('[', ']', ':') >= 0 || keyword.Contains('…')) return false;
        foreach (var ch in keyword)
            if (ch > 127 && char.ToUpperInvariant(ch) != char.ToLowerInvariant(ch)) return false;
        return true;
    }

    private sealed record Pattern(byte[] Bytes, bool IgnoreCase);

    /// <summary>行里是否含有任一模式。区分大小写的模式直接找；不区分的（已是小写）在行转成小写的副本里找，副本缓冲区复用。</summary>
    private static bool ContainsAny(ReadOnlySpan<byte> line, Pattern[] patterns, ref byte[]? lower)
    {
        foreach (var pattern in patterns)
            if (!pattern.IgnoreCase && line.IndexOf(pattern.Bytes) >= 0) return true;
        if (lower is null) return false;
        if (lower.Length < line.Length)
        {
            ConversationStore.ReturnBuffer(lower);
            lower = ConversationStore.RentBuffer(line.Length);
        }
        var target = lower.AsSpan(0, line.Length);
        if (Ascii.ToLower(line, target, out _) != OperationStatus.Done)
            for (var i = 0; i < line.Length; i++)
                target[i] = line[i] is >= (byte)'A' and <= (byte)'Z' ? (byte)(line[i] + 32) : line[i];
        foreach (var pattern in patterns)
            if (pattern.IgnoreCase && target.IndexOf(pattern.Bytes) >= 0) return true;
        return false;
    }

    private static void Keep(Queue<Hit> queue, Hit hit, int limit)
    {
        queue.Enqueue(hit);
        if (queue.Count > limit) queue.Dequeue();
    }

    /// <summary>消息的可检索文本：文字、图片和文件占位；去掉程序记录。</summary>
    internal static string Transcript(ChatTurn turn) => string.Join(" ", turn.Parts.Select(part => part switch
    {
        TextPart text when !ToolCallRecord.IsRecord(text.Text) => text.Text,
        ImagePart => "[图片]",
        AudioPart audio => audio.Placeholder,
        VideoPart => VideoPart.Placeholder,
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
