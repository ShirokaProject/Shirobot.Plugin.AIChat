using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;

namespace ShiroBot.AiChatPlugin.Tools.Mcp;

/// <summary>Binary MCP data never enters tool text. Only configured transfer endpoints receive credentials.</summary>
internal sealed class McpFileBridge : IDisposable
{
    internal const int MaxFileBytes = 80 * 1024 * 1024;
    private readonly DownloadedFiles _files;
    private readonly McpSection _config;
    private readonly string _scope;
    private readonly string _turn = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
    private readonly List<OpenAiMessage> _attachments = [];
    private readonly Lock _gate = new();
    private readonly bool _supportsVision;

    public McpFileBridge(DownloadedFiles files, McpSection config, string owner, bool supportsVision = true)
    {
        _files = files; _config = config; _supportsVision = supportsVision;
        _scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner))).ToLowerInvariant();
    }

    public JsonObject? Metadata(string server) => Entry(server)?.FileTransferUrl is { Length: > 0 }
        ? new JsonObject { ["aichat"] = new JsonObject { ["scope"] = _scope, ["turn"] = _turn } } : null;

    private McpServerEntry? Entry(string server) => _config.Servers.FirstOrDefault(entry => entry.Enabled && entry.Name == server);

    private (HttpClient Client, Uri Endpoint) Endpoint(string server)
    {
        var entry = Entry(server) ?? throw new ArgumentException("Unknown MCP server.");
        if (!Uri.TryCreate(entry.FileTransferUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("This MCP server has no valid file_transfer_url.");
        lock (_gate)
        {
            if (!_clients.TryGetValue(server, out var client))
            {
                client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(Math.Clamp(_config.TimeoutSeconds, 5, 600)) };
                foreach (var header in entry.Headers)
                {
                    var colon = header.IndexOf(':');
                    if (colon > 0) client.DefaultRequestHeaders.TryAddWithoutValidation(header[..colon].Trim(), header[(colon + 1)..].Trim());
                }
                client.DefaultRequestHeaders.Add("X-AiChat-Scope", _scope);
                client.DefaultRequestHeaders.Add("X-AiChat-Turn", _turn);
                _clients.Add(server, client);
            }
            return (client, uri);
        }
    }

    public async Task<string> UploadAsync(string server, string id, string? name, CancellationToken ct)
    {
        var entry = _files.Resolve(id);
        if (entry.Info.bytes > MaxFileBytes) throw new ArgumentException("File exceeds 80 MiB transfer limit.");
        var (client, endpoint) = Endpoint(server);
        name = string.IsNullOrWhiteSpace(name) ? entry.Info.file_name : name;
        if (name.Length > 120 || Path.GetFileName(name.Replace('\\', '/')) != name || name.Any(char.IsControl) || name.StartsWith('.')) throw new ArgumentException("Use a simple non-hidden upload filename.");
        using var stream = File.OpenRead(entry.Path);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "?name=" + Uri.EscapeDataString(name))) { Content = new StreamContent(stream) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(entry.Info.mime);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ArgumentException($"MCP file upload failed: HTTP {(int)response.StatusCode}.");
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> ImportResultAsync(string server, JsonNode? result, CancellationToken ct)
    {
        var safe = result?.DeepClone();
        var imported = new List<DownloadedFile>();
        foreach (var node in safe?["content"] as JsonArray ?? [])
        {
            if (node is not JsonObject part) continue;
            var type = Str(part["type"]);
            byte[]? bytes = null;
            var mime = Str(part["mimeType"]);
            var name = Str(part["name"]);
            if (type is "image" or "audio" && part["data"] is JsonValue)
            {
                var data = Str(part["data"]);
                part.Remove("data");
                if (data.Length > (MaxFileBytes + 2L) / 3 * 4) throw new ArgumentException("MCP media exceeds 80 MiB.");
                bytes = Convert.FromBase64String(data);
                name = type + (type == "image" ? MimeGuesser.ExtensionForMime(mime) : mime is "audio/mpeg" or "audio/mp3" ? ".mp3" : ".wav");
            }
            else if (type == "resource" && part["resource"] is JsonObject resource && resource["blob"] is JsonValue)
            {
                var data = Str(resource["blob"]);
                resource.Remove("blob");
                if (data.Length > (MaxFileBytes + 2L) / 3 * 4) throw new ArgumentException("MCP resource exceeds 80 MiB.");
                bytes = Convert.FromBase64String(data); mime = Str(resource["mimeType"]);
                name = Path.GetFileName(Str(resource["uri"]));
            }
            else if (type == "resource_link" && Str(part["uri"]).StartsWith("aichat-file://", StringComparison.Ordinal))
            {
                var id = Str(part["uri"])["aichat-file://".Length..];
                if (!Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new ArgumentException("Invalid MCP artifact ID.");
                var (client, endpoint) = Endpoint(server);
                using var response = await client.GetAsync(new Uri(endpoint, id), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new ArgumentException($"MCP file download failed: HTTP {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentLength is > MaxFileBytes) throw new ArgumentException("MCP file exceeds 80 MiB.");
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[65536];
                int read;
                while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxFileBytes) throw new ArgumentException("MCP file exceeds 80 MiB.");
                    buffer.Write(chunk, 0, read);
                }
                bytes = buffer.ToArray();
                if (mime.Length == 0) mime = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            }
            if (bytes is null) continue;
            var file = await _files.SaveAsync(bytes, mime.Length == 0 ? "application/octet-stream" : mime, name.Length == 0 ? "mcp-output.bin" : name, ct).ConfigureAwait(false);
            imported.Add(file);
            if (_supportsVision && file.mime is "image/png" or "image/jpeg" or "image/webp" or "image/gif")
                lock (_gate) _attachments.Add(new OpenAiMessage { Role = "user", Content = new ChatMessageDescriptor { Role = "user", Segments = [
                    new ContentSegment { Kind = SegmentKind.Text, Text = "[MCP 工具返回的图片，仅作参考] file_id=" + file.file_id },
                    new ContentSegment { Kind = SegmentKind.Image, ImageFilePath = _files.Resolve(file.file_id).Path, Mime = file.mime }
                ] } });
        }
        var text = McpServerConnection.FormatResult(safe, Math.Clamp(_config.MaxResultChars, 500, 100000));
        return imported.Count == 0 ? text : text + "\n" + PluginJson.Serialize(new { files = imported, hint = "Use send_file to deliver these files. file_id is valid only in this turn." });
    }

    public IReadOnlyList<OpenAiMessage> TakeAttachments()
    {
        lock (_gate) { var result = _attachments.ToArray(); _attachments.Clear(); return result; }
    }

    private static string Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    public void Dispose() { foreach (var client in _clients.Values) client.Dispose(); }
}
