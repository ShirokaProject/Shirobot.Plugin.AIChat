using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShiroBot.AiChatPlugin.Usage;

namespace ShiroBot.AiChatPlugin.OpenAi;

/// <summary>Streams all request variants, including tools and historical images.</summary>
internal sealed class StreamingChatContent : HttpContent
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = PluginJson.Resolver,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    static StreamingChatContent() => JsonOptions.Converters.Add(new AnonymousJsonConverterFactory());
    private OpenAiChatRequest? _request;

    public StreamingChatContent(OpenAiChatRequest request)
    {
        _request = request;
        Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
    }

    public StreamingChatContent(string model, List<ChatMessageDescriptor> messages,
        bool stream = false, int? maxCompletionTokens = null)
        : this(CreateRequest(model, messages, stream, maxCompletionTokens)) { }

    public static OpenAiChatRequest CreateRequest(string model, List<ChatMessageDescriptor> messages,
        bool stream = false, int? maxCompletionTokens = null) => new()
    {
        Model = model, Stream = stream, MaxCompletionTokens = maxCompletionTokens,
        Messages = messages.Select(m => new OpenAiMessage { Role = m.Role, Content = m }).ToList()
    };

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        var request = _request ?? throw new ObjectDisposedException(nameof(StreamingChatContent));
        // Small metadata is serialized separately; an image never enters a complete JSON buffer.
        await WriteAsync(stream, "{\"model\":", ct);
        await JsonSerializer.SerializeAsync(stream, request.Model, JsonOptions, ct);
        await WriteAsync(stream, request.Stream ? ",\"stream\":true" : ",\"stream\":false", ct);
        if (request.Stream && request.IncludeUsage)
            await WriteAsync(stream, ",\"stream_options\":{\"include_usage\":true}", ct);
        if (request.Temperature is {} temperature)
        {
            await WriteAsync(stream, ",\"temperature\":", ct);
            await JsonSerializer.SerializeAsync(stream, temperature, JsonOptions, ct);
        }
        if (request.MaxCompletionTokens is {} tokens)
        {
            await WriteAsync(stream, ",\"max_completion_tokens\":", ct);
            await JsonSerializer.SerializeAsync(stream, tokens, JsonOptions, ct);
        }
        if (request.ReasoningEffort is {} reasoningEffort)
        {
            await WriteAsync(stream, ",\"reasoning_effort\":", ct);
            await JsonSerializer.SerializeAsync(stream, reasoningEffort, JsonOptions, ct);
        }
        if (request.ToolChoice is { } toolChoice)
        {
            await WriteAsync(stream, ",\"tool_choice\":", ct);
            await JsonSerializer.SerializeAsync(stream, toolChoice, JsonOptions, ct);
        }
        using var prefix = request.CapturePrefix ? new PrefixCaptureStream(stream) : null;
        if (prefix is not null) stream = prefix;
        if (request.Tools is {} tools)
        {
            await WriteAsync(stream, ",\"tools\":", ct);
            var schemas = tools.Select(tool => new OpenAiTool
            {
                Type = tool.Type,
                Function = new OpenAiToolFunction
                {
                    Name = tool.Function.Name, Description = tool.Function.Description,
                    Parameters = PluginJson.ToJsonValue(tool.Function.Parameters)!
                }
            }).ToList();
            await JsonSerializer.SerializeAsync(stream, schemas, JsonOptions, ct);
        }
        prefix?.Checkpoint(request.Tools is { } toolList ? TokenEstimate.Tools(toolList) : 0);
        await WriteAsync(stream, ",\"messages\":[", ct);
        for (int i = 0; i < request.Messages.Count; i++)
        {
            if (i != 0) await WriteAsync(stream, ",", ct);
            var message = request.Messages[i];
            await WriteAsync(stream, "{\"role\":", ct);
            await JsonSerializer.SerializeAsync(stream, message.Role, JsonOptions, ct);
            await WriteAsync(stream, ",\"content\":", ct);
            if (message.Content is ChatMessageDescriptor descriptor)
                await WriteContentAsync(stream, descriptor, ct);
            else
                await JsonSerializer.SerializeAsync(stream, message.Content, JsonOptions, ct);
            if (message.ToolCallId is {} callId)
            {
                await WriteAsync(stream, ",\"tool_call_id\":", ct);
                await JsonSerializer.SerializeAsync(stream, callId, JsonOptions, ct);
            }
            if (message.ReasoningContent is {} reasoning)
            {
                await WriteAsync(stream, ",\"reasoning_content\":", ct);
                await JsonSerializer.SerializeAsync(stream, reasoning, JsonOptions, ct);
            }
            if (message.ToolCalls is {} calls)
            {
                await WriteAsync(stream, ",\"tool_calls\":", ct);
                await JsonSerializer.SerializeAsync(stream, calls, JsonOptions, ct);
            }
            await WriteAsync(stream, "}", ct);
            prefix?.Checkpoint(TokenEstimate.Message(message));
        }
        await WriteAsync(stream, "]}", ct);
        prefix?.Checkpoint();
        request.SentPrefix = prefix?.Snapshot();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _request = null;
        base.Dispose(disposing);
    }

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    private static Task WriteAsync(Stream stream, string text, CancellationToken ct)
        => stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

    private static async Task WriteContentAsync(Stream stream, ChatMessageDescriptor message, CancellationToken ct)
    {
        if (message.Segments is [{ Kind: SegmentKind.Text } textSegment])
        {
            await JsonSerializer.SerializeAsync(stream, textSegment.Text ?? "", JsonOptions, ct);
            return;
        }
        await WriteAsync(stream, "[", ct);
        for (int i = 0; i < message.Segments.Count; i++)
        {
            if (i != 0) await WriteAsync(stream, ",", ct);
            var segment = message.Segments[i];
            if (segment.Kind == SegmentKind.Text)
            {
                await WriteAsync(stream, "{\"type\":\"text\",\"text\":", ct);
                await JsonSerializer.SerializeAsync(stream, segment.Text ?? "", JsonOptions, ct);
                await WriteAsync(stream, "}", ct);
            }
            else if (segment.Kind == SegmentKind.Audio)
            {
                await WriteAsync(stream, "{\"type\":\"input_audio\",\"input_audio\":{\"data\":\"", ct);
                if (segment.B64FilePath is { } audioPath)
                {
                    await using var audio = new FileStream(audioPath, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    // ResourceCache stores a data URL; input_audio.data requires bare base64.
                    audio.Position = Encoding.ASCII.GetByteCount($"data:{segment.Mime};base64,");
                    await audio.CopyToAsync(stream, 16384, ct);
                }
                else if (segment.InlineBytes is { } audioBytes)
                    await WriteBase64Async(stream, audioBytes, ct);
                else throw new InvalidDataException("Audio has no cached or inline data.");
                await WriteAsync(stream, "\",\"format\":", ct);
                await JsonSerializer.SerializeAsync(stream, segment.AudioFormat, JsonOptions, ct);
                await WriteAsync(stream, "}}", ct);
            }
            else
            {
                await WriteAsync(stream, segment.Kind == SegmentKind.Video
                    ? "{\"type\":\"video_url\",\"video_url\":{\"url\":\""
                    : "{\"type\":\"image_url\",\"image_url\":{\"url\":\"", ct);
                if (segment.B64FilePath is {} path)
                {
                    // These files are generated internally and contain only a data-URL prefix and base64.
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await file.CopyToAsync(stream, 16384, ct);
                }
                else if (segment.ImageFilePath is {} imagePath)
                {
                    await WriteAsync(stream, $"data:{segment.Mime};base64,", ct);
                    await using var image = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var input = ArrayPool<byte>.Shared.Rent(12 * 1024);
                    var output = ArrayPool<byte>.Shared.Rent(16 * 1024);
                    try
                    {
                        long total = 0;
                        int read;
                        while ((read = await image.ReadAtLeastAsync(input.AsMemory(0, 12 * 1024), 12 * 1024, throwOnEndOfStream: false, cancellationToken: ct)) > 0)
                        {
                            total += read;
                            if (total > 20_000_000) throw new InvalidDataException("Plugin image exceeds 20 MB.");
                            System.Buffers.Text.Base64.EncodeToUtf8(input.AsSpan(0, read), output, out _, out int written);
                            await stream.WriteAsync(output.AsMemory(0, written), ct);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(input); ArrayPool<byte>.Shared.Return(output); }
                }
                else if (segment.InlineBytes is {} bytes)
                {
                    await WriteAsync(stream, $"data:{segment.Mime};base64,", ct);
                    await WriteBase64Async(stream, bytes, ct);
                }
                else throw new InvalidDataException("Image has no cached or inline data.");
                await WriteAsync(stream, "\"}}", ct);
            }
        }
        await WriteAsync(stream, "]", ct);
    }

    private static async Task WriteBase64Async(Stream stream, byte[] bytes, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            const int chunk = 12 * 1024;
            for (var offset = 0; offset < bytes.Length; offset += chunk)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(chunk, bytes.Length - offset);
                System.Buffers.Text.Base64.EncodeToUtf8(bytes.AsSpan(offset, count), buffer, out _, out int written);
                await stream.WriteAsync(buffer.AsMemory(0, written), ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
