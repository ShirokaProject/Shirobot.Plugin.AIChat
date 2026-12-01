namespace ShiroBot.AiChatPlugin.Conversation;

/// <summary>
/// 按键分配的互斥锁，用于让同一用户在同一会话里的请求按顺序处理。
/// 引用计数归零时移除，不会随用户数量无限增长。
/// </summary>
internal sealed class KeyedLocks<TKey> where TKey : notnull
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int References;
    }

    private readonly Dictionary<TKey, Entry> _entries = new();
    private readonly Lock _gate = new();

    /// <summary>当前登记的键数量（含等待中的），用于测试。</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public async Task<IDisposable> AcquireAsync(TKey key, CancellationToken ct)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries[key] = entry = new Entry();
            entry.References++;
        }
        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Return(key, entry, release: false);
            throw;
        }
        return new Releaser(this, key, entry);
    }

    /// <summary>该键是否已被持有（有请求正在处理）。</summary>
    public bool IsHeld(TKey key)
    {
        lock (_gate) return _entries.TryGetValue(key, out var entry) && entry.Gate.CurrentCount == 0;
    }

    private void Return(TKey key, Entry entry, bool release)
    {
        if (release) entry.Gate.Release();
        lock (_gate)
        {
            if (--entry.References == 0) _entries.Remove(key);
        }
    }

    private sealed class Releaser(KeyedLocks<TKey> owner, TKey key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Return(key, entry, release: true);
        }
    }
}
