using System.Text.Json.Serialization;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.Tools.Memory;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Tools.Web;
using ShiroBot.AiChatPlugin.Tools.Timers;
using ShiroBot.AiChatPlugin.UserState;

namespace ShiroBot.AiChatPlugin;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PluginConfig))]
[JsonSerializable(typeof(Dictionary<string, TavilyKeyState>))]
[JsonSerializable(typeof(ChatTurn))]
[JsonSerializable(typeof(DownloadedFile))]
[JsonSerializable(typeof(ConversationMetadata))]
[JsonSerializable(typeof(List<ConversationActivity.Entry>))]
[JsonSerializable(typeof(Dictionary<string, UserSettings>))]
[JsonSerializable(typeof(List<TimerJob>))]
[JsonSerializable(typeof(List<TimerDeliveryCount>))]
[JsonSerializable(typeof(List<MemoryEntry>))]
[JsonSerializable(typeof(OpenAiChatRequest))]
[JsonSerializable(typeof(OpenAiChatResponse))]
internal partial class PluginJsonContext : JsonSerializerContext { }
