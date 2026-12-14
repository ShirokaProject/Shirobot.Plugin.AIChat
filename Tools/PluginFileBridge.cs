using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>File handles cross the trusted plugin contract without exposing local paths in model text.</summary>
internal sealed class PluginFileBridge(DownloadedFiles files, bool supportsVision)
{
    private readonly List<OpenAiMessage> _images = [];
    private readonly Lock _gate = new();

    internal IReadOnlyList<ChatToolFile> Resolve(JsonObject arguments)
    {
        if (arguments["file_ids"] is null) return [];
        if (arguments["file_ids"] is not JsonArray ids || ids.Count > 16) throw new ArgumentException("file_ids must contain at most 16 current-turn IDs.");
        return ids.Select(id => id is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new ArgumentException("file_ids must contain strings."))
            .Distinct(StringComparer.Ordinal).Select(id =>
            {
                var file = files.Resolve(id);
                return new ChatToolFile(id, file.Info.file_name, file.Info.mime, file.Info.bytes, file.Path);
            }).ToArray();
    }

    internal async Task<string> ImportAsync(ChatToolResult result, CancellationToken ct)
    {
        if (result.Files is not { Count: > 0 } attachments) return result.Content;
        if (attachments.Count > 16) throw new ArgumentException("Plugin returned too many files.");
        var imported = new List<DownloadedFile>();
        foreach (var attachment in attachments)
        {
            if (!Path.IsPathFullyQualified(attachment.LocalPath)) throw new ArgumentException("Plugin output must be an absolute snapshot path.");
            await using var source = File.OpenRead(attachment.LocalPath);
            if (source.Length > Tools.Mcp.McpFileBridge.MaxFileBytes) throw new ArgumentException("Plugin output exceeds 80 MiB.");
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            int read;
            while ((read = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > Tools.Mcp.McpFileBridge.MaxFileBytes) throw new ArgumentException("Plugin output exceeds 80 MiB.");
                buffer.Write(chunk, 0, read);
            }
            var saved = await files.SaveAsync(buffer.ToArray(), attachment.Mime, attachment.FileName, ct).ConfigureAwait(false);
            imported.Add(saved);
            if (supportsVision && saved.mime is "image/png" or "image/jpeg" or "image/webp" or "image/gif")
                lock (_gate) _images.Add(new OpenAiMessage { Role = "user", Content = new ChatMessageDescriptor { Role = "user", Segments = [
                    new ContentSegment { Kind = SegmentKind.Text, Text = "[插件工具返回的图片，仅作参考] file_id=" + saved.file_id },
                    new ContentSegment { Kind = SegmentKind.Image, ImageFilePath = files.Resolve(saved.file_id).Path, Mime = saved.mime }
                ] } });
        }
        return result.Content + "\n" + PluginJson.Serialize(new { files = imported, hint = "Use send_file to deliver these files. file_id is valid only in this turn." });
    }

    internal IReadOnlyList<OpenAiMessage> TakeAttachments()
    {
        lock (_gate) { var images = _images.ToArray(); _images.Clear(); return images; }
    }
}
