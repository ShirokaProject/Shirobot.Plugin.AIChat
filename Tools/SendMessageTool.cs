using System.Text.Json;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>
/// 任务进行中给用户发进度消息，例如开始联网前说“在查了，稍等”。
/// 最终回答仍作为正常回复输出；每次请求限制条数，避免刷屏。
/// </summary>
internal sealed class SendMessageTool(Func<string, CancellationToken, Task> send, int maxMessages = SendMessageTool.DefaultMaxMessages) : IChatTool
{
    internal const string Name = "send_message";
    internal const int DefaultMaxMessages = 3;
    internal const int MaxChars = 200;
    private int _sent;

    /// <summary>本次请求已发出的进度消息条数。</summary>
    public int Sent => Volatile.Read(ref _sent);

    public int MaxCallsPerTurn => maxMessages;

    public string SystemPrompt =>
        "预计要多步联网、读多个页面或其他耗时较长的处理时，先调用 send_message 发一句简短的进度提示（例如“在查了，稍等一下”），再开始处理；" +
        "很长的任务中途可以再报一次进度。最终答案不要用 send_message 发，直接作为回复输出。简单问题、一步就能答的问题不要发进度。" +
        $"每次最多 {maxMessages} 条，每条不超过 {MaxChars} 字。";

    public OpenAiTool Definition { get; } = new()
    {
        Function = new OpenAiToolFunction
        {
            Name = Name,
            Description = "Send a short progress message to the user right away while you keep working (e.g. before a long multi-step lookup). " +
                          "Not for the final answer, which goes in your normal reply.",
            Parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "text" },
                properties = new { text = new { type = "string", description = "A short progress note in your usual voice." } }
            }
        }
    };

    public async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        string text;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("text", out var value) ||
                value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                return "send_message.text was missing or empty.";
            text = value.GetString()!.Trim();
        }
        catch (JsonException)
        {
            return "send_message arguments were invalid JSON.";
        }

        if (text.Length > MaxChars) return $"Message too long ({text.Length} chars, max {MaxChars}). Shorten it; put details in the final reply.";
        if (Interlocked.Increment(ref _sent) > maxMessages)
        {
            Interlocked.Decrement(ref _sent);
            return $"Progress message limit ({maxMessages}) reached; not sent. Continue the task and give the result in the final reply.";
        }

        try
        {
            await send(text, ct).ConfigureAwait(false);
            return "Sent. Continue the task; do not repeat this message in the final reply.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Decrement(ref _sent);
            BotLog.Warning($"[AiChat] 进度消息发送失败: {ex.Message}");
            return "Progress message failed to send. Continue the task.";
        }
    }

    public void Dispose()
    {
    }
}
