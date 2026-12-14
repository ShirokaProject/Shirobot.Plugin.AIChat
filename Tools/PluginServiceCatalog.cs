using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.AiChatPlugin.Tools;

internal sealed record PluginServiceCandidate(string ProviderId, string Service, string Description,
    JsonObject Parameters, string Protocol)
{
    public string SuggestedName => Regex.Replace(Service, "[^A-Za-z0-9_-]", "_")[..Math.Min(Service.Length, 64)];
}

internal static partial class PluginServiceCatalog
{
    internal static IReadOnlyList<PluginServiceCandidate> List(IBotContext context) => context.Services.Find("")
        .Where(info => info.ProviderId != "AiChatPlugin")
        .Select(Read).OfType<PluginServiceCandidate>()
        .OrderBy(info => info.ProviderId, StringComparer.Ordinal).ThenBy(info => info.Service, StringComparer.Ordinal).ToArray();

    private static PluginServiceCandidate? Read(PluginServiceInfo info)
    {
        try
        {
            var metadata = info.MetadataUtf8.IsEmpty ? info.Metadata : JsonNode.Parse(info.MetadataUtf8.Span);
            var parameters = metadata?["parameters"] as JsonObject ?? metadata?["input_schema"] as JsonObject;
            var protocol = metadata?["protocol"]?.GetValue<string>() ?? (info.Name.StartsWith("chat.tool.", StringComparison.Ordinal) ? "chat-tool" : "json");
            if (protocol is not ("json" or "context-v1" or "chat-tool")) return null;
            return new(info.ProviderId, info.Name, metadata?["description"]?.GetValue<string>() ?? "",
                parameters is null ? EmptyParameters() : (JsonObject)parameters.DeepClone(), protocol);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    internal static JsonObject EmptyParameters() => new() { ["type"] = "object", ["properties"] = new JsonObject() };

    internal static JsonObject Parameters(PluginToolEntry entry, PluginServiceCandidate candidate)
    {
        var schema = string.IsNullOrWhiteSpace(entry.Parameters) ? (JsonObject)candidate.Parameters.DeepClone()
            : JsonNode.Parse(entry.Parameters) as JsonObject ?? throw new ArgumentException("参数格式必须是 JSON Schema 对象。");
        if (schema["type"]?.GetValue<string>() != "object" || schema["properties"] is not JsonObject)
            throw new ArgumentException("参数 Schema 必须声明 type=object 和 properties。");
        if (candidate.Protocol is "context-v1" or "chat-tool")
            schema["properties"]!["file_ids"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Current-turn attachment IDs from get_input_files/http_fetch; copied into the service's trusted context." };
        return schema;
    }

    internal static void Validate(PluginToolEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProviderId) || entry.ProviderId.Length > 200 ||
            string.IsNullOrWhiteSpace(entry.Service) || entry.Service.Length > 200 || !ToolName().IsMatch(entry.Name))
            throw new ArgumentException("请填写提供方插件、完整接口名以及 1–64 位工具名（字母、数字、下划线或短横线）。");
        if (entry.Description.Length > 4000 || entry.Prompt.Length > 20000 || entry.Parameters.Length > 50000)
            throw new ArgumentException("工具说明、提示词或 Schema 长度超出限制。");
        if (!string.IsNullOrWhiteSpace(entry.Parameters)) Parameters(entry, new(entry.ProviderId, entry.Service, "", EmptyParameters(), "json"));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ToolName();
}
