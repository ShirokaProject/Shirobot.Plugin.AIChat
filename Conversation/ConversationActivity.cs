using System.Text;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin.Conversation;

/// <summary>
/// 记录每个会话最后一次保存对话的时间和所用模型，供闲置压缩判断。会话文件名是摘要、不能反推会话，
/// 所以把会话标识一起记下；持久化到插件数据目录，重启后仍能找到闲置的会话。
/// </summary>
internal sealed class ConversationActivity
{
    internal sealed record Entry(string InstanceId, ChatScene Scene, string PeerId, string UserId, long LastAt, string Model)
    {
        public ConversationKey Key => new(InstanceId, Scene, PeerId, UserId);
    }

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _dirty;

    public ConversationActivity(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path) && PluginJson.Deserialize<List<Entry>>(File.ReadAllText(path, Encoding.UTF8)) is { } saved)
                foreach (var entry in saved) _entries[entry.Key.ToFileSafeString()] = entry;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 读取会话活动记录失败，闲置压缩从头开始计时: {ex.Message}");
        }
    }

    /// <summary>会话刚保存了一轮对话。</summary>
    public void Touch(ConversationKey key, string model, DateTimeOffset at)
    {
        lock (_gate)
        {
            _entries[key.ToFileSafeString()] = new Entry(key.InstanceId, key.Scene, key.PeerId, key.UserId, at.ToUnixTimeMilliseconds(), model);
            _dirty = true;
        }
    }

    /// <summary>取出已经闲置够久的会话并从记录里移除：每段闲置期只处理一次，之后有新对话才会再记录。</summary>
    public List<Entry> TakeIdle(DateTimeOffset now, TimeSpan idle)
    {
        var cutoff = (now - idle).ToUnixTimeMilliseconds();
        lock (_gate)
        {
            var due = _entries.Where(pair => pair.Value.LastAt <= cutoff).ToList();
            foreach (var pair in due) _entries.Remove(pair.Key);
            if (due.Count > 0) _dirty = true;
            return due.Select(pair => pair.Value).OrderBy(entry => entry.LastAt).ToList();
        }
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>有变化时写盘；写临时文件再替换，避免半截文件。</summary>
    public void Save()
    {
        string json;
        lock (_gate)
        {
            if (!_dirty) return;
            json = PluginJson.Serialize(_entries.Values.ToList());
            _dirty = false;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            lock (_gate) _dirty = true;
            BotLog.Warning($"[AiChat] 保存会话活动记录失败: {ex.Message}");
        }
    }
}
