using System.Collections.Concurrent;
using System.Text;

namespace ShiroBot.AiChatPlugin.Conversation;

/// <summary>
/// 同一会话里仍在处理（多轮工具、联网等）的请求。会话锁只在读历史和写历史时持有，
/// 期间其他人的请求照常处理；它们通过这里知道还有哪些请求在进行，避免重复处理或抢答。
/// 这份列表只附在本次请求末尾，不写进历史，也不进 system prompt，不影响前缀缓存。
/// </summary>
internal sealed class ActiveTurns
{
    internal sealed record Entry(string Speaker, string Excerpt, DateTimeOffset StartedAt);

    private readonly ConcurrentDictionary<ConversationKey, ConcurrentDictionary<Guid, Entry>> _turns = new();

    public IDisposable Register(ConversationKey key, string speaker, string text, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        var excerpt = text.ReplaceLineEndings(" ").Trim();
        if (excerpt.Length > 60) excerpt = excerpt[..60] + "…";
        _turns.GetOrAdd(key, _ => new ConcurrentDictionary<Guid, Entry>())[id] = new Entry(speaker, excerpt, now);
        return new Registration(this, key, id);
    }

    public IReadOnlyList<Entry> Snapshot(ConversationKey key) =>
        _turns.TryGetValue(key, out var entries) ? entries.Values.OrderBy(entry => entry.StartedAt).ToList() : [];

    /// <summary>给模型看的说明；没有其他进行中的请求时返回空字符串。</summary>
    public string Describe(ConversationKey key, DateTimeOffset now)
    {
        var entries = Snapshot(key);
        if (entries.Count == 0) return "";
        var text = new StringBuilder("[同一会话中还有进行中的请求：它们会自己发出结果，不要替它们回答，也不要重复去做；被问到进度时可以说明正在处理]");
        foreach (var entry in entries)
        {
            var seconds = Math.Max(0, (int)(now - entry.StartedAt).TotalSeconds);
            text.Append($"\n- {entry.Speaker}（{seconds} 秒前）：{entry.Excerpt}");
        }
        return text.ToString();
    }

    private void Remove(ConversationKey key, Guid id)
    {
        if (!_turns.TryGetValue(key, out var entries)) return;
        entries.TryRemove(id, out _);
        if (entries.IsEmpty) _turns.TryRemove(new KeyValuePair<ConversationKey, ConcurrentDictionary<Guid, Entry>>(key, entries));
    }

    private sealed class Registration(ActiveTurns owner, ConversationKey key, Guid id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Remove(key, id);
        }
    }
}
