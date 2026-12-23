using System.Collections.Concurrent;
using System.Text;

namespace ShiroBot.AiChatPlugin.Conversation;

/// <summary>
/// 同一会话里仍在处理（多轮工具、联网等）的请求。会话锁只在读历史和写历史时持有，
/// 期间其他请求（包括同一用户的下一条）照常处理；它们通过这里看到进行中的任务和进度，
/// 也可以在模型决定时通过工具往正在运行的任务末尾追加补充提示词。
/// 这份列表只附在本次请求末尾，不写进历史，也不进 system prompt，不影响前缀缓存。
/// </summary>
internal sealed class ActiveTurns
{
    internal sealed record SteeringNote(string From, string Instruction, DateTimeOffset CreatedAt);

    internal sealed record Entry(
        string Id,
        string Speaker,
        string Excerpt,
        DateTimeOffset StartedAt,
        int Round,
        string? LastStatus,
        DateTimeOffset? UpdatedAt);

    private readonly ConcurrentDictionary<ConversationKey, ConcurrentDictionary<string, TurnHandle>> _turns = new();
    private int _nextId;

    public TurnHandle Register(ConversationKey key, string speaker, string text, DateTimeOffset now)
    {
        var id = $"t{Interlocked.Increment(ref _nextId)}";
        var excerpt = Clip(text, 60);
        var handle = new TurnHandle(this, key, id, speaker, excerpt, now);
        _turns.GetOrAdd(key, _ => new ConcurrentDictionary<string, TurnHandle>(StringComparer.Ordinal))[id] = handle;
        return handle;
    }

    public IReadOnlyList<Entry> Snapshot(ConversationKey key) =>
        _turns.TryGetValue(key, out var entries)
            ? entries.Values.Select(handle => handle.ToEntry()).OrderBy(entry => entry.StartedAt).ToList()
            : [];

    /// <summary>给模型看的说明；没有其他进行中的请求时返回空字符串。</summary>
    public string Describe(ConversationKey key, DateTimeOffset now)
    {
        var entries = Snapshot(key);
        if (entries.Count == 0) return "";
        var text = new StringBuilder("[同一会话中还有进行中的请求（仅供按需参考，不是本次要回答的对象）：你的首要任务是正常回应上方当前发言人的消息。只有当当前发言人明确询问某个进行中任务的进度时，才根据下方进度回答；只有当当前发言人明确要给它补充要求或干预时，才调用 steer_active_request。如果当前消息与下方进行中的请求无关，请完全忽略它们，直接正常回答当前发言人，绝不要回复“正在制作中”，也不要替它们回答或重复去做。]");
        foreach (var entry in entries)
        {
            var seconds = Math.Max(0, (int)(now - entry.StartedAt).TotalSeconds);
            text.Append($"\n- [{entry.Id}] {entry.Speaker}（{seconds} 秒前）：{entry.Excerpt}");
            if (!string.IsNullOrEmpty(entry.LastStatus))
            {
                var roundText = entry.Round > 0 ? $"第 {entry.Round} 轮，" : "";
                text.Append($"｜进度：{roundText}{entry.LastStatus}");
            }
            else if (entry.Round > 0)
            {
                text.Append($"｜进度：第 {entry.Round} 轮");
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// 向同一会话里正在进行的另一个请求追加补充提示词。
    /// targetId 为空且恰好只有一个其他进行中请求时自动选中它。
    /// </summary>
    public (bool Ok, string Message) TrySteer(ConversationKey key, string? targetId, string from, string instruction,
        DateTimeOffset now, string? excludeId = null)
    {
        if (!_turns.TryGetValue(key, out var entries))
            return (false, "当前会话没有正在进行中的其他请求。");

        var others = entries.Values
            .Where(handle => excludeId is null || !string.Equals(handle.Id, excludeId, StringComparison.Ordinal))
            .OrderBy(handle => handle.StartedAt)
            .ToList();
        if (others.Count == 0)
            return (false, "当前会话没有正在进行中的其他请求。");

        TurnHandle? target;
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            var normalized = targetId.Trim().TrimStart('#');
            target = others.FirstOrDefault(handle => string.Equals(handle.Id, normalized, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return (false, $"未找到编号为 {normalized} 的进行中请求。当前可用：{string.Join("、", others.Select(h => h.Id))}。");
        }
        else if (others.Count == 1)
        {
            target = others[0];
        }
        else
        {
            return (false, $"当前有多个进行中的请求，请指定 task_id：{string.Join("、", others.Select(h => $"[{h.Id}] {h.Speaker}: {h.Excerpt}"))}。");
        }

        target.EnqueueSteering(from, instruction, now);
        return (true, $"已向进行中的请求 [{target.Id}]（{target.Speaker}）追加补充提示词，它会在下一轮工具循环读取，不打断当前执行。");
    }

    private void Remove(ConversationKey key, string id)
    {
        if (!_turns.TryGetValue(key, out var entries)) return;
        entries.TryRemove(id, out _);
        if (entries.IsEmpty) _turns.TryRemove(new KeyValuePair<ConversationKey, ConcurrentDictionary<string, TurnHandle>>(key, entries));
    }

    private static string Clip(string text, int max)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }

    internal sealed class TurnHandle(ActiveTurns owner, ConversationKey key, string id, string speaker, string excerpt, DateTimeOffset startedAt) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly ConcurrentQueue<SteeringNote> _steering = new();
        private int _round;
        private string? _lastStatus;
        private DateTimeOffset? _updatedAt;
        private int _disposed;

        public string Id => id;
        public string Speaker => speaker;
        public string Excerpt => excerpt;
        public DateTimeOffset StartedAt => startedAt;

        public void ReportToolRound(int round, IEnumerable<string> toolNames)
        {
            var names = string.Join("、", toolNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(4));
            var status = string.IsNullOrEmpty(names) ? "思考中" : $"正在调用 {names}";
            lock (_gate)
            {
                _round = round;
                _lastStatus = Clip(status, 80);
                _updatedAt = DateTimeOffset.UtcNow;
            }
        }

        public void ReportProgress(string status)
        {
            if (string.IsNullOrWhiteSpace(status)) return;
            lock (_gate)
            {
                _lastStatus = Clip(status, 80);
                _updatedAt = DateTimeOffset.UtcNow;
            }
        }

        public void EnqueueSteering(string from, string instruction, DateTimeOffset now)
        {
            var text = instruction.Trim();
            if (text.Length > 500) text = text[..500] + "…";
            _steering.Enqueue(new SteeringNote(string.IsNullOrWhiteSpace(from) ? "用户" : from, text, now));
        }

        public IReadOnlyList<SteeringNote> DrainSteering()
        {
            if (_steering.IsEmpty) return [];
            var drained = new List<SteeringNote>();
            while (_steering.TryDequeue(out var note)) drained.Add(note);
            return drained;
        }

        public Entry ToEntry()
        {
            lock (_gate) return new Entry(id, speaker, excerpt, startedAt, _round, _lastStatus, _updatedAt);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Remove(key, id);
        }
    }
}
