using System.Text.Json;
using ShiroBot.AiChatPlugin.OpenAi;

namespace ShiroBot.AiChatPlugin.Tools.Mcp;

internal sealed class McpUploadFileTool(McpFileBridge bridge, Func<string, string?> refusal) : IChatTool
{
    public int MaxCallsPerTurn => int.MaxValue;
    public string SystemPrompt => "需要用Python处理聊天附件时，先get_input_files取得file_id，再upload_mcp_file传进沙盒。使用返回的相对路径运行脚本，export_file取回结果后用send_file发送。不要把文件base64放进代码或工具参数。";
    public OpenAiTool Definition { get; } = new() { Function = new() { Name = "upload_mcp_file",
        Description = "Upload a current-turn file_id (chat attachment, download or generated file) into a configured MCP sandbox. Returns its task-relative path.",
        Parameters = new { type = "object", additionalProperties = false, required = new[] { "server", "file_id" }, properties = new {
            server = new { type = "string", description = "MCP server name, e.g. python." }, file_id = new { type = "string" },
            file_name = new { type = "string", description = "Optional simple filename inside the sandbox." } } } } };
    public async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            var root = document.RootElement;
            var server = root.GetProperty("server").GetString() ?? "";
            if (refusal(server) is { } denied) return denied;
            return await bridge.UploadAsync(server, root.GetProperty("file_id").GetString() ?? "",
                root.TryGetProperty("file_name", out var name) ? name.GetString() : null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException or HttpRequestException)
        { return "MCP upload failed: " + ex.Message; }
    }
    public void Dispose() { }
}
