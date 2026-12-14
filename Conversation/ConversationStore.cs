using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin.Conversation;

/// <summary>
/// 会话仓库。不在内存中缓存 turns，每次请求从磁盘加载、处理完立即释放。
/// 只保留轻量的 per-key 锁确保同一会话串行。SharedPrompt/SharedModel 持久化到 metadata 文件。
/// </summary>
internal sealed class ConversationStore
{
    /// <summary>会话文件中保存历史摘要的特殊行，始终位于第一行。</summary>
    internal const string SummaryRole = "summary";
    /// <summary>会话文件中保存记忆本快照的特殊行，位于摘要之后。</summary>
    internal const string MemorySnapshotRole = "memory_snapshot";
    private const string LegacySummaryPrefix = "[对话摘要] ";

    private readonly ConcurrentDictionary<ConversationKey, SemaphoreSlim> _locks = new();
    /// <summary>只保护 metadata 文件的读改写，持有时间极短，与会话锁无关。</summary>
    private readonly Lock _metadataGate = new();
    private readonly string _conversationsDir;
    private readonly bool _persist;
    private readonly JsonSerializerOptions _jsonOptions;

    public ConversationStore(string pluginRootDir, bool persist)
    {
        _conversationsDir = Path.Combine(pluginRootDir, "data", "conversations");
        _persist = persist;
        _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            TypeInfoResolver = PluginJson.Resolver,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        if (_persist)
        {
            Directory.CreateDirectory(_conversationsDir);
        }
    }

    /// <summary>
    /// 从磁盘加载会话状态（turns + metadata），调用方处理完后应调用 <see cref="ReleaseAsync"/>。
    /// 返回的 state 只在当前请求生命周期内有效。
    /// </summary>
    public async Task<ConversationState> AcquireAsync(ConversationKey key, CancellationToken ct = default)
    {
        var lk = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await lk.WaitAsync(ct).ConfigureAwait(false);

        var state = new ConversationState(key);
        if (_persist)
        {
            LoadTurnsFromDisk(state);
            LoadMetadataFromDisk(state);
        }
        return state;
    }

    /// <summary>
    /// 释放会话锁。调用方在处理完请求后必须调用。
    /// </summary>
    public void Release(ConversationKey key)
    {
        if (_locks.TryGetValue(key, out var lk))
        {
            lk.Release();
        }
    }

    /// <summary>
    /// 追加一对 user+assistant turn。压缩成功时已重写历史，否则追加到磁盘。
    /// 调用方必须已通过 AcquireAsync 持有锁。
    /// </summary>
    public async Task AppendTurnsAsync(ConversationState state, ChatTurn userTurn, ChatTurn assistantTurn,
        Func<Task<bool>>? compact = null)
    {
        var storedUserTurn = StripTransientPayloads(userTurn);
        state.Turns.Add(storedUserTurn);
        state.Turns.Add(assistantTurn);

        var compacted = false;
        try
        {
            compacted = compact is not null && await compact().ConfigureAwait(false);
        }
        finally
        {
            if (_persist && !compacted)
                await AppendToDiskAsync(state.Key, storedUserTurn, assistantTurn).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 保存共享会话的 metadata（SharedPrompt/SharedModel）到磁盘。
    /// </summary>
    /// <summary>只读取 metadata（共享模型、共享提示词、清空时间），不加载历史，也不占会话锁。</summary>
    public ConversationState LoadMetadata(ConversationKey key)
    {
        var state = new ConversationState(key);
        if (_persist)
            lock (_metadataGate) LoadMetadataFromDisk(state);
        return state;
    }

    /// <summary>
    /// 保存共享模型和共享提示词。清空时间以磁盘上的为准，避免拿着旧状态覆盖期间发生的 #clear。
    /// </summary>
    public void SaveMetadata(ConversationState state)
    {
        if (!_persist) return;
        lock (_metadataGate)
        {
            var current = new ConversationState(state.Key);
            LoadMetadataFromDisk(current);
            WriteMetadata(state.Key, state.SharedPrompt, state.SharedModel, current.ClearedAt);
        }
    }

    private void WriteMetadata(ConversationKey key, string? sharedPrompt, string? sharedModel, long? clearedAt)
    {

        var path = GetMetadataFile(key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var meta = new ConversationMetadata
            {
                SharedPrompt = sharedPrompt,
                SharedModel = sharedModel,
                ClearedAt = clearedAt
            };
            var json = PluginJson.Serialize(meta, _jsonOptions);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, json, Encoding.UTF8);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 保存会话 metadata 失败: {ex.Message}");
        }
    }

    /// <summary>清空对话历史并记下清空时间；metadata（SharedModel/SharedPrompt）保留。</summary>
    public void Clear(ConversationKey key, DateTimeOffset clearedAt)
    {
        if (!_persist) return;

        try
        {
            var path = GetConversationFile(key);
            if (File.Exists(path)) File.Delete(path);
            // 归档是压缩前的原文，#clear 要求忘掉的内容也包括它。
            var archive = GetArchiveFile(key);
            if (File.Exists(archive)) File.Delete(archive);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 清理会话文件失败: {ex.Message}");
        }

        // 记下清空时间，之后附带群聊上下文时不再带上清空之前的消息。
        lock (_metadataGate)
        {
            var state = new ConversationState(key);
            LoadMetadataFromDisk(state);
            WriteMetadata(key, state.SharedPrompt, state.SharedModel, clearedAt.ToUnixTimeMilliseconds());
        }
    }

    /// <summary>最近一次 #clear 的时间；没有清空过时返回 null。</summary>
    public DateTimeOffset? GetClearedAt(ConversationKey key)
    {
        var state = LoadMetadata(key);
        return state.ClearedAt is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    /// <summary>
    /// 在 context compact 后，用当前内存中的 turns 完整重写会话文件。
    /// </summary>
    public async Task RewriteAsync(ConversationState state, bool throwOnFailure = false)
    {
        if (!_persist) return;

        var path = GetConversationFile(state.Key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tempPath = path + ".tmp";
            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             useAsync: true))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                if (!string.IsNullOrWhiteSpace(state.Summary))
                {
                    var summary = new ChatTurn(SummaryRole, [new TextPart(state.Summary)], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await writer.WriteLineAsync(PluginJson.Serialize(summary, _jsonOptions)).ConfigureAwait(false);
                }
                if (state.MemorySnapshot is { } snapshot)
                {
                    var line = new ChatTurn(MemorySnapshotRole, [new TextPart(PluginJson.Serialize(snapshot))], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await writer.WriteLineAsync(PluginJson.Serialize(line, _jsonOptions)).ConfigureAwait(false);
                }
                foreach (var turn in state.Turns)
                {
                    await writer.WriteLineAsync(PluginJson.Serialize(turn, _jsonOptions)).ConfigureAwait(false);
                }
            }

            if (File.Exists(path))
                File.Replace(tempPath, path, destinationBackupFileName: null);
            else
                File.Move(tempPath, path);
        }
        catch (Exception ex) when (!throwOnFailure)
        {
            BotLog.Warning($"[AiChat] 重写会话文件失败 {path}: {ex.Message}");
        }
    }

    /// <summary>比较两次读取的历史是否同一条消息：按落盘格式序列化。</summary>
    internal string Fingerprint(ChatTurn turn) => PluginJson.Serialize(turn, _jsonOptions);

    private static ChatTurn StripTransientPayloads(ChatTurn turn)
    {
        var hasTransient = false;
        foreach (var part in turn.Parts)
        {
            if (part is ImagePart { CachePath: null } or AudioPart or VideoPart)
            {
                hasTransient = true;
                break;
            }
        }

        if (!hasTransient) return turn;

        var stripped = new List<ChatPart>(turn.Parts.Count);
        foreach (var part in turn.Parts)
        {
            stripped.Add(part switch
            {
                ImagePart { CachePath: null } => new TextPart(ImagePart.HistoryPlaceholder),
                AudioPart audio => new TextPart(audio.Placeholder),
                VideoPart => new TextPart(VideoPart.Placeholder),
                _ => part
            });
        }

        return turn with { Parts = stripped };
    }

    /// <summary>旧版本记录的“[生成图片：…]”读取时换成程序记录格式，避免模型模仿这段文字代替工具调用。</summary>
    internal static ChatTurn UpgradeGeneratedImageRecord(ChatTurn turn)
    {
        if (turn.Role != "assistant" || turn.Parts is not [TextPart { Text: var text }, ..] ||
            !text.StartsWith(ImagePart.LegacyGeneratedPrefix, StringComparison.Ordinal) || !turn.Parts.Any(p => p is ImagePart))
            return turn;
        var prompt = text[ImagePart.LegacyGeneratedPrefix.Length..];
        if (prompt.EndsWith(']')) prompt = prompt[..^1];
        return turn with { Parts = [new TextPart(ImagePart.GeneratedRecord(prompt)), .. turn.Parts.Skip(1)] };
    }

    private void LoadTurnsFromDisk(ConversationState state)
    {
        var path = GetConversationFile(state.Key);
        if (!File.Exists(path)) return;

        try
        {
            var lines = File.ReadLines(path, Encoding.UTF8);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    var turn = PluginJson.Deserialize<ChatTurn>(line, _jsonOptions);
                    if (turn is null) continue;
                    if (turn.Role == SummaryRole)
                        state.Summary = string.Concat(turn.Parts.OfType<TextPart>().Select(p => p.Text));
                    else if (turn.Role == MemorySnapshotRole)
                        state.MemorySnapshot = PluginJson.Deserialize<List<Tools.Memory.MemoryEntry>>(
                            string.Concat(turn.Parts.OfType<TextPart>().Select(p => p.Text))) ?? [];
                    else
                        state.Turns.Add(UpgradeGeneratedImageRecord(turn));
                }
                catch (JsonException ex)
                {
                    BotLog.Warning($"[AiChat] 跳过损坏的会话行: {ex.Message}");
                }
            }

            // 旧版本把摘要存成第一条 assistant 消息，读取时转为历史摘要。
            if (state.Summary is null && state.Turns.Count > 0 && state.Turns[0] is { Role: "assistant" } first &&
                first.Parts is [TextPart { Text: var legacy }] && legacy.StartsWith(LegacySummaryPrefix, StringComparison.Ordinal))
            {
                state.Summary = legacy[LegacySummaryPrefix.Length..];
                state.Turns.RemoveAt(0);
            }
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 读取会话失败 {path}: {ex.Message}");
        }
    }

    private void LoadMetadataFromDisk(ConversationState state)
    {
        var path = GetMetadataFile(state.Key);
        if (!File.Exists(path)) return;

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var meta = PluginJson.Deserialize<ConversationMetadata>(json, _jsonOptions);
            if (meta is not null)
            {
                state.SharedPrompt = meta.SharedPrompt;
                state.SharedModel = meta.SharedModel;
                state.ClearedAt = meta.ClearedAt;
            }
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 读取会话 metadata 失败: {ex.Message}");
        }
    }

    private async Task AppendToDiskAsync(ConversationKey key, ChatTurn userTurn, ChatTurn assistantTurn)
    {
        var path = GetConversationFile(key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

            await writer.WriteLineAsync(PluginJson.Serialize(userTurn, _jsonOptions)).ConfigureAwait(false);
            await writer.WriteLineAsync(PluginJson.Serialize(assistantTurn, _jsonOptions)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 写入会话文件失败 {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// 把即将并入摘要的原文追加到会话归档。只追加不改写；压缩重试可能让同一条出现两次，检索时按落盘内容去重。
    /// 调用方必须持有会话锁（或在压缩写回前调用）。失败只记日志，不阻止压缩。
    /// </summary>
    public async Task AppendArchiveAsync(ConversationKey key, IReadOnlyList<ChatTurn> turns)
    {
        if (!_persist || turns.Count == 0) return;
        var path = GetArchiveFile(key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            foreach (var turn in turns)
                await writer.WriteLineAsync(PluginJson.Serialize(StripTransientPayloads(turn), _jsonOptions)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 写入会话归档失败 {path}: {ex.Message}");
        }
    }

    /// <summary>读取整个会话归档（去重、按时间顺序）。只用于测试和小归档；检索请用 <see cref="ScanArchive"/>。</summary>
    public List<ChatTurn> ReadArchive(ConversationKey key)
    {
        var result = new List<ChatTurn>();
        ScanArchive(key, (line, _) =>
        {
            if (ParseArchiveLine(line) is { } turn) result.Add(turn);
        });
        result.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return result;
    }

    /// <summary>
    /// 按字节逐行扫描会话归档，回调拿到的是缓冲区里的原始 UTF-8 行，只在回调期间有效。
    /// 不把文件读进内存、也不为每行分配字符串：缓冲区从对象池租用，去重只记每行的 64 位哈希
    /// （压缩重试会把同一条再追加一次）。返回扫描到的不重复行数；归档不存在时返回 0。
    /// </summary>
    public long ScanArchive(ConversationKey key, ArchiveLineVisitor visit, CancellationToken ct = default) =>
        _persist ? ScanLines(GetArchiveFile(key), visit, dedupe: true, ct) : 0;

    /// <summary>
    /// 超过这个大小的缓冲区不放回共享池：共享池会把还回去的数组一直留着，一次超长行就会让内存降不回来。
    /// 这类缓冲区直接分配、用完交给 GC。
    /// </summary>
    internal const int MaxPooledBufferBytes = 1024 * 1024;

    internal static byte[] RentBuffer(int minimumLength) =>
        minimumLength <= MaxPooledBufferBytes ? ArrayPool<byte>.Shared.Rent(minimumLength) : GC.AllocateUninitializedArray<byte>(minimumLength);

    internal static void ReturnBuffer(byte[] buffer)
    {
        if (buffer.Length <= MaxPooledBufferBytes) ArrayPool<byte>.Shared.Return(buffer);
    }

    private static long ScanLines(string path, ArchiveLineVisitor visit, bool dedupe, CancellationToken ct)
    {
        if (!File.Exists(path)) return 0;
        var buffer = RentBuffer(64 * 1024);
        var seen = dedupe ? new HashSet<ulong>() : null;
        long count = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            int start = 0, end = 0;
            while (true)
            {
                var newline = buffer.AsSpan(start, end - start).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    Emit(buffer.AsSpan(start, newline));
                    start += newline + 1;
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    end -= start;
                    start = 0;
                }
                if (end == buffer.Length)
                {
                    // 一行比缓冲区还长（很少见，例如很长的文件摘录）：换一个更大的缓冲区。
                    var larger = RentBuffer(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, larger, 0, end);
                    ReturnBuffer(buffer);
                    buffer = larger;
                }
                var read = stream.Read(buffer, end, buffer.Length - end);
                if (read == 0)
                {
                    if (end > start) Emit(buffer.AsSpan(start, end - start));
                    break;
                }
                end += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BotLog.Warning($"[AiChat] 读取会话归档失败 {Path.GetFileName(path)}: {ex.Message}");
        }
        finally
        {
            ReturnBuffer(buffer);
        }
        return count;

        void Emit(ReadOnlySpan<byte> line)
        {
            if (line.EndsWith((byte)'\r')) line = line[..^1];
            if (line.Trim((byte)' ').IsEmpty) return;
            if (seen is not null && !seen.Add(LineHash(line))) return;
            visit(line, count++);
        }
    }

    /// <summary>解析一行归档（UTF-8）；损坏的行返回 null。</summary>
    public ChatTurn? ParseArchiveLine(ReadOnlySpan<byte> line)
    {
        try { return JsonSerializer.Deserialize<ChatTurn>(line, _jsonOptions) is { } turn ? UpgradeGeneratedImageRecord(turn) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>文字在归档行里的写法（与落盘相同的 JSON 转义，例如中文写成 \uXXXX），用来在解析前粗筛。</summary>
    public string EscapeForArchive(string text) => PluginJson.Serialize(text, _jsonOptions)[1..^1];

    private static ReadOnlySpan<byte> TimestampMarker => "\"Timestamp\":"u8;

    /// <summary>不解析整行，直接取出 "Timestamp" 的值；取不到时返回 null。</summary>
    public static long? ArchiveLineTimestamp(ReadOnlySpan<byte> line)
    {
        var index = line.LastIndexOf(TimestampMarker);
        if (index < 0) return null;
        var digits = line[(index + TimestampMarker.Length)..];
        var length = digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        if (length < 0) length = digits.Length;
        return System.Buffers.Text.Utf8Parser.TryParse(digits[..length], out long value, out _) ? value : null;
    }

    /// <summary>
    /// 删除所有归档里早于 cutoff 的行；文件变空时删除文件。返回删掉的行数。
    /// 归档按时间追加，开头那行不早于 cutoff 时整个文件跳过；需要清理时逐行复制到临时文件，不整个读进内存。
    /// </summary>
    public int PruneArchives(DateTimeOffset cutoff)
    {
        if (!_persist || !Directory.Exists(_conversationsDir)) return 0;
        var removed = 0;
        var cutoffMs = cutoff.ToUnixTimeMilliseconds();
        foreach (var path in Directory.EnumerateFiles(_conversationsDir, "*" + ArchiveSuffix))
        {
            var temporary = path + ".tmp";
            try
            {
                if (FirstLineTimestamp(path) is not { } first || first >= cutoffMs) continue;
                var fileRemoved = 0;
                var kept = 0;
                using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    ScanLines(path, (line, _) =>
                    {
                        if (ArchiveLineTimestamp(line) is { } at && at < cutoffMs)
                        {
                            fileRemoved++;
                            return;
                        }
                        output.Write(line);
                        output.WriteByte((byte)'\n');
                        kept++;
                    }, dedupe: false, CancellationToken.None);
                }
                removed += fileRemoved;
                if (fileRemoved == 0) File.Delete(temporary);
                else if (kept == 0)
                {
                    File.Delete(temporary);
                    File.Delete(path);
                }
                else File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex)
            {
                BotLog.Warning($"[AiChat] 清理会话归档失败 {Path.GetFileName(path)}: {ex.Message}");
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
            }
        }
        return removed;
    }

    private static long? FirstLineTimestamp(string path)
    {
        long? first = null;
        var found = false;
        // 只需要第一条非空行；回调里记下后让扫描尽快结束。
        using var stop = new CancellationTokenSource();
        try
        {
            ScanLines(path, (line, _) =>
            {
                if (found) return;
                found = true;
                first = ArchiveLineTimestamp(line);
                stop.Cancel();
            }, dedupe: false, stop.Token);
        }
        catch (OperationCanceledException) { }
        return first;
    }

    /// <summary>FNV-1a 64 位，只用于归档行去重。</summary>
    private static ulong LineHash(ReadOnlySpan<byte> line)
    {
        var hash = 14695981039346656037UL;
        foreach (var value in line)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private const string ArchiveSuffix = ".archive.jsonl";

    private string GetArchiveFile(ConversationKey key)
        => Path.Combine(_conversationsDir, key.ToFileSafeString() + ArchiveSuffix);

    private string GetConversationFile(ConversationKey key)
        => Path.Combine(_conversationsDir, key.ToFileSafeString() + ".jsonl");

    private string GetMetadataFile(ConversationKey key)
        => Path.Combine(_conversationsDir, key.ToFileSafeString() + ".meta.json");
}

/// <summary>归档扫描回调：line 是缓冲区里的一行原始 UTF-8，只在回调期间有效；index 是不重复行的序号。</summary>
internal delegate void ArchiveLineVisitor(ReadOnlySpan<byte> line, long index);

/// <summary>
/// 会话元数据，持久化共享设置。
/// </summary>
internal sealed class ConversationMetadata
{
    public string? SharedPrompt { get; set; }
    public string? SharedModel { get; set; }
    public long? ClearedAt { get; set; }
}
