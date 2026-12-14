using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Tools.Mcp;
using ShiroBot.SDK.Plugin;
using ShiroBot.SDK.Models;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>Explicitly configured adapters for ordinary plugin services and legacy chat tools.</summary>
internal sealed class PluginChatTool : IChatTool, IToolAttachments
{
    private readonly IBotContext _context;
    private readonly PluginServiceCandidate _service;
    private readonly ChatToolContext _chat;
    private readonly PluginFileBridge? _files;
    private readonly PluginToolEntry _registration;
    private readonly Func<PluginToolEntry, bool>? _isRegistered;
    internal Func<JsonObject, CancellationToken, Task<IReadOnlyList<ChatToolImage>>>? ResolveImages { get; set; }

    private PluginChatTool(IBotContext context, PluginServiceCandidate service, PluginToolEntry entry,
        ChatToolContext chat, PluginFileBridge? files, Func<PluginToolEntry, bool>? isRegistered)
    {
        _context = context;
        _service = service;
        _chat = chat;
        _files = files;
        _registration = entry;
        _isRegistered = isRegistered;
        SystemPrompt = entry.Prompt;
        var description = string.IsNullOrWhiteSpace(entry.Description) ? service.Description : entry.Description;
        Definition = new OpenAiTool { Function = new OpenAiToolFunction {
            Name = entry.Name, Description = $"[{service.ProviderId}] {description[..Math.Min(description.Length, 1000)]}",
            Parameters = McpChatTool.Schema(PluginServiceCatalog.Parameters(entry, service)) } };
    }

    public OpenAiTool Definition { get; }
    public string SystemPrompt { get; }
    public int MaxCallsPerTurn => int.MaxValue;
    internal string ImageCatalog { get; set; } = "";
    public List<ChatAfterReply> FollowUps { get; } = [];

    public static List<PluginChatTool> Discover(IBotContext context, ChatToolContext chat,
        ISet<string> reserved, IReadOnlyCollection<PluginToolEntry> registrations, PluginFileBridge? files = null,
        IReadOnlyCollection<string>? disabled = null, Func<PluginToolEntry, bool>? isRegistered = null)
    {
        if (registrations.Count == 0) return [];
        var services = PluginServiceCatalog.List(context);
        var names = new HashSet<string>(reserved, StringComparer.Ordinal);
        var tools = new List<PluginChatTool>();
        foreach (var entry in registrations)
        {
            if (!Allowed(context, chat, entry) || disabled?.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) == true) continue;
            var service = services.FirstOrDefault(info => info.ProviderId == entry.ProviderId && info.Service == entry.Service);
            if (service is null || names.Contains(entry.Name) || string.IsNullOrWhiteSpace(entry.Description) && string.IsNullOrWhiteSpace(service.Description)) continue;
            try
            {
                PluginServiceCatalog.Validate(entry);
                tools.Add(new PluginChatTool(context, service, entry, chat, files, isRegistered));
                names.Add(entry.Name);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException) { }
        }
        return tools.OrderBy(tool => tool.Definition.Function.Name, StringComparer.Ordinal).ToList();
    }

    private static bool Allowed(IBotContext context, ChatToolContext chat, PluginToolEntry entry) => entry.Enabled &&
        (!chat.Proactive || entry.AllowProactive) && (!entry.AdminOnly || chat.InstanceId is { Length: > 0 } instance &&
            chat.SenderId is { Length: > 0 } user && context.IsAdmin(new UserReference(instance, user)));

    public async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        JsonObject args;
        try { args = string.IsNullOrWhiteSpace(arguments) ? new() : JsonNode.Parse(arguments) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { return "Tool arguments must be a JSON object."; }
        if (!Allowed(_context, _chat, _registration) || _isRegistered?.Invoke(_registration) == false)
            return "This tool is no longer enabled for this conversation.";
        // A provider unloaded or replaced after discovery must never receive this registration's call.
        if (!_context.Services.Find(_service.Service).Any(info => info.Name == _service.Service && info.ProviderId == _service.ProviderId))
            return "This tool is not available right now. Reply with text instead.";
        ChatToolResult? result;
        try
        {
            ReadOnlyMemory<byte> request;
            if (_service.Protocol == "json") request = System.Text.Encoding.UTF8.GetBytes(args.ToJsonString());
            else
            {
                var chat = _chat with { Files = _files?.Resolve(args) };
                if (ResolveImages is not null) chat = chat with { Images = await ResolveImages(args, ct).ConfigureAwait(false) };
                if (_service.Protocol == "chat-tool") request = ShiroBot.SDK.Plugin.PluginJson.Serialize(new ChatToolCall(args, chat));
                else
                {
                    var business = (JsonObject)args.DeepClone();
                    business.Remove("file_ids");
                    var context = ShiroBot.SDK.Plugin.PluginJson.ToNode(chat)!.AsObject();
                    context["task_id"] = context["turn_id"]?.DeepClone();
                    context.Remove("turn_id");
                    request = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["arguments"] = business, ["context"] = context }.ToJsonString());
                }
            }
            var response = await _context.Services.CallUtf8Async(_service.Service, request, ct).ConfigureAwait(false);
            if (_service.Protocol == "json") return response.IsEmpty ? "null" : System.Text.Encoding.UTF8.GetString(response.Span);
            result = ShiroBot.SDK.Plugin.PluginJson.Deserialize<ChatToolResult>(response.Span);
        }
        catch (PluginServiceUnavailableException) { return "This tool is not available right now. Reply with text instead."; }
        catch (PluginServiceException ex) { return $"Tool failed: {ex.RemoteMessage}. Reply with text instead."; }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or FormatException or JsonException)
        { return "附件选择或服务结果读取失败，请检查本轮 file_id 和接口格式。"; }
        if (result is null) return "This tool returned no result.";
        if (_service.Protocol == "chat-tool" && result.AfterReply is { Name.Length: > 0 } after) FollowUps.Add(after);
        try { return _files is null ? result.Content : await _files.ImportAsync(result, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is ArgumentException or IOException or InvalidOperationException)
        { return "Plugin file transfer failed: " + ex.Message; }
    }

    public IReadOnlyList<OpenAiMessage> TakeAttachments() => _files?.TakeAttachments() ?? [];
    public void Dispose() { }
}
