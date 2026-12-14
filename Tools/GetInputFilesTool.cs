using System.Text.Json;
using ShiroBot.AiChatPlugin.OpenAi;

namespace ShiroBot.AiChatPlugin.Tools;

internal sealed class GetInputFilesTool(Func<string?, CancellationToken, Task<string>> collect) : IChatTool
{
    public int MaxCallsPerTurn => int.MaxValue;
    public string SystemPrompt => "get_input_files读取当前消息及引用/转发中的文件、图片、音频和视频，返回只在本轮有效的file_id；也可按当前会话的message_id读取附件。插件工具的file_ids参数可直接接收这些ID；使用MCP时可用upload_mcp_file上传。";
    public OpenAiTool Definition { get; } = new() { Function = new() { Name = "get_input_files",
        Description = "Retrieve files, images, audio and videos from the current message and its quotes/forwards, or another message in the current conversation. Returns file_id handles for plugin tools, upload_mcp_file or send_file.",
        Parameters = new { type = "object", additionalProperties = false, properties = new {
            message_id = new { type = "string", description = "Optional message ID in this conversation. Omit for current input." } } } } };
    public async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            var id = document.RootElement.TryGetProperty("message_id", out var value) ? value.GetString() : null;
            if (id is { Length: > 256 } || id?.Any(char.IsControl) == true) return "Invalid message_id.";
            return await collect(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or ArgumentException or InvalidOperationException)
        { return "Attachment retrieval failed: " + ex.Message; }
    }
    public void Dispose() { }
}
