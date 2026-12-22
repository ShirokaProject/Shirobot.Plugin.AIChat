using System.Text.Json;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>
/// 允许新请求在模型判断需要时，向同一会话里正在运行的另一个请求追加补充提示词。
/// 不会打断对方，也不会改动对方已有前缀缓存（对方只在工具循环末尾追加）。
/// </summary>
internal sealed class SteerActiveRequestTool(
    ActiveTurns activeTurns,
    ConversationKey key,
    string speaker,
    Func<string?> currentTurnId) : IChatTool
{
    internal const string Name = "steer_active_request";
    internal const int MaxChars = 500;

    public int MaxCallsPerTurn => 3;

    public string SystemPrompt =>
        "如果本轮附加信息显示同一会话还有正在进行的请求，且用户当前消息是在给那个任务补充要求、纠正方向、追加条件或干预执行，" +
        "可调用 steer_active_request 把补充提示词送进那个正在处理的请求（不会打断它，也不会破坏前缀缓存）。" +
        "如果只是询问进度，不要调用此工具，直接根据附加信息里的进度回答即可。";

    public OpenAiTool Definition { get; } = new()
    {
        Function = new OpenAiToolFunction
        {
            Name = Name,
            Description = "Inject a supplementary instruction into an already running request in this conversation without cancelling it or breaking its prompt cache.",
            Parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "instruction" },
                properties = new
                {
                    task_id = new { type = "string", description = "Optional ID of the running request (e.g. t1). May be omitted when there is only one other running request." },
                    instruction = new { type = "string", description = "Concise supplementary requirement or steering prompt to append to the running request." }
                }
            }
        }
    };

    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        string? taskId = null;
        string instruction;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Task.FromResult("steer_active_request arguments must be a JSON object.");
            if (!document.RootElement.TryGetProperty("instruction", out var value) ||
                value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                return Task.FromResult("steer_active_request.instruction was missing or empty.");
            instruction = value.GetString()!.Trim();
            if (document.RootElement.TryGetProperty("task_id", out var idValue) && idValue.ValueKind == JsonValueKind.String)
                taskId = idValue.GetString();
        }
        catch (JsonException)
        {
            return Task.FromResult("steer_active_request arguments were invalid JSON.");
        }

        if (instruction.Length > MaxChars)
            return Task.FromResult($"Instruction too long ({instruction.Length} chars, max {MaxChars}). Please shorten it.");

        var (_, message) = activeTurns.TrySteer(key, taskId, speaker, instruction, DateTimeOffset.UtcNow, currentTurnId());
        return Task.FromResult(message);
    }

    public void Dispose()
    {
    }
}
