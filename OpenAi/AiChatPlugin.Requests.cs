using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.Delivery;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.AiChatPlugin;

/// <summary>上游请求：重试和备用模型、拼装发送给模型的消息（图片、程序记录、本次附加内容）。</summary>
public sealed partial class AiChatPlugin
{
    private async Task<string> ExecuteWithRetryAsync(Func<Task<string>> operation, CancellationToken ct,
        bool retryTransientHttpErrors = false)
    {
        var maxAttempts = Math.Clamp(_config.Default.RetryOnTimeoutMaxAttempts, 1, 5);
        var delayMs = Math.Clamp(_config.Default.RetryOnTimeoutDelayMs, 100, 10_000);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var result = await operation().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < maxAttempts &&
                (ex is TaskCanceledException or HttpRequestException or EmptyUpstreamResponseException ||
                    retryTransientHttpErrors && ex is UpstreamHttpException { IsTransient: true }))
            {
                var reason = ex switch
                {
                    EmptyUpstreamResponseException => "空响应",
                    UpstreamHttpException http => $"HTTP {(int)http.StatusCode}",
                    _ => ex.GetType().Name
                };
                var delay = TimeSpan.FromMilliseconds(delayMs * attempt);
                BotLog.Warning($"[AiChat] 上游请求第 {attempt}/{maxAttempts} 次失败 ({reason})，{delay.TotalMilliseconds:0}ms 后重试。");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> ExecuteReplyAttemptAsync(OfficialReplyDelivery delivery,
        Func<Func<string, Task>?, Task<string>> operation, CancellationToken ct = default)
    {
        var streaming = delivery.IsStreaming;
        try
        {
            return await operation(streaming ? delivery.AppendAsync : null).ConfigureAwait(false);
        }
        catch (Exception ex) when (streaming && !ct.IsCancellationRequested && ex is not ToolRoundResponseFailedException)
        {
            BotLog.Warning($"[AiChat] 上游流式请求失败，改用普通文本请求: {ex.Message}");
            await delivery.DisableStreamingAsync().ConfigureAwait(false);
            // 不支持 SSE、响应截断或请求失败时，重建非流式请求；后续仍使用原有重试/备用模型规则。
            return await operation(null).ConfigureAwait(false);
        }
    }

    private async Task<string> ExecuteTextWithFallbackAsync(ModelEntry model,
        Func<ModelEntry, Task<string>> operation, CancellationToken ct, bool retryTransientHttpErrors = false)
    {
        var names = _config.Default.FallbackModels;
        var next = 0;
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GetModelDisplayId(model) };
        while (true)
        {
            try
            {
                return await ExecuteWithRetryAsync(() => operation(model), ct, retryTransientHttpErrors).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not ToolRoundResponseFailedException &&
                (ex is not OperationCanceledException || ex is TaskCanceledException))
            {
                ModelEntry? fallback = null;
                while (next < names.Length)
                {
                    var name = names[next++];
                    var candidate = ResolveModel(name);
                    if (candidate is null)
                    {
                        BotLog.Warning($"[AiChat] 备用模型 {name} 未注册，跳过。");
                        continue;
                    }
                    if (!attempted.Add(GetModelDisplayId(candidate))) continue;
                    fallback = candidate;
                    break;
                }
                if (fallback is null) throw;
                BotLog.Warning($"[AiChat] 模型 {GetModelDisplayId(model)} 请求失败，回退到 {GetModelDisplayId(fallback)}: {ex.Message}");
                model = fallback;
            }
        }
    }

    private List<OpenAiMessage> BuildOpenAiMessages(string systemPrompt, IReadOnlyList<ChatTurn> history, ChatTurn currentUserTurn,
        IReadOnlyList<ChatPart>? extras = null, bool supportsVision = true, bool supportsAudio = false, bool supportsVideo = false)
        => BuildVisionMessages(systemPrompt, history, currentUserTurn, supportsVision, extras, supportsAudio, supportsVideo)
            .Select(message => new OpenAiMessage { Role = message.Role, Content = message }).ToList();

    private List<ChatMessageDescriptor> BuildMessageDescriptors(string systemPrompt, IReadOnlyList<ChatTurn> history, ChatTurn currentUserTurn,
        IReadOnlyList<ChatPart>? extras = null)
        => BuildVisionMessages(systemPrompt, history, currentUserTurn, true, extras);

    /// <summary>
    /// 拼装发送给模型的消息。图片记忆轮数为 0 时只发本条消息的图片，附在最后一条消息末尾；
    /// 大于 0 时图片留在各自原来的消息里（见 <see cref="SelectInlineImages"/>），已发过的图片下一轮仍在同一位置，前缀缓存不断。
    /// </summary>
    /// <param name="extras">只属于本次请求的内容（会话上下文、程序附加参考等），单独成一条放在当前用户消息之后，不进历史。</param>
    internal List<ChatMessageDescriptor> BuildVisionMessages(string systemPrompt, IReadOnlyList<ChatTurn> history, ChatTurn current, bool supportsVision,
        IReadOnlyList<ChatPart>? extras = null, bool supportsAudio = false, bool supportsVideo = false)
    {
        var messages = new List<ChatMessageDescriptor>
        {
            new() { Role = "system", Segments = [new() { Kind = SegmentKind.Text, Text = systemPrompt }] }
        };
        var limit = Math.Clamp(_config.History.MaxImagesPerRequest, 1, 16);
        var inline = supportsVision && _config.History.ImageMemoryTurns > 0 ? SelectInlineImages(history, current, limit) : null;
        // 程序记录存在助手消息里，发送时移到下一条用户消息开头：留在助手消息里时模型会当成自己说过的话并照着写。
        var records = new List<string>();
        ChatMessageDescriptor UserWithRecords(ChatTurn turn, int index)
        {
            var descriptor = inline is null
                ? TurnToDescriptor(turn, _ => false, ImagePart.HistoryPlaceholder, supportsAudio && index == history.Count, supportsVideo && index == history.Count)
                : TurnToDescriptor(turn, part => inline.Contains((index, part)), ImagePart.NotAttachedPlaceholder, supportsAudio && index == history.Count, supportsVideo && index == history.Count);
            if (records.Count == 0) return descriptor;
            descriptor.Segments.Insert(0, new ContentSegment
            {
                Kind = SegmentKind.Text,
                Text = string.Join("\n", records.Select(ToolCallRecord.ForUserSide)) + "\n"
            });
            records.Clear();
            return descriptor;
        }
        for (var index = 0; index < history.Count; index++)
        {
            var turn = history[index];
            if (turn.Role != "assistant")
            {
                messages.Add(UserWithRecords(turn, index));
                continue;
            }
            var texts = turn.Parts.OfType<TextPart>().Select(part => part.Text).ToList();
            records.AddRange(texts.Where(ToolCallRecord.IsRecord));
            var reply = string.Concat(texts.Where(text => !ToolCallRecord.IsRecord(text)));
            if (reply.Length > 0)
                messages.Add(new ChatMessageDescriptor
                {
                    Role = "assistant",
                    Segments = [new ContentSegment { Kind = SegmentKind.Text, Text = reply }]
                });
        }
        messages.Add(UserWithRecords(current, history.Count));
        if (extras is { Count: > 0 }) messages.Add(TurnToDescriptor(new ChatTurn("user", [.. extras], current.Timestamp), false));
        if (inline is not null)
        {
            BotLog.Info($"[AiChat] 本轮携带图片 {inline.Count} 张（留在原消息中），上限 {limit}，历史图片记忆轮数 {_config.History.ImageMemoryTurns}");
            return messages;
        }
        if (!supportsVision) return messages;

        var selected = new List<ChatPart>();
        foreach (var image in current.Parts.OfType<ImagePart>().Take(limit))
        {
            selected.Add(new TextPart("[本条用户消息或引用中的图片]"));
            selected.Add(image);
        }
        // 图片并进最后一条消息（有本次附加内容时就是那一条），不再单独成一条：上游常在“最后一条消息之前”留缓存点，
        // 图片单独一条时那个点落在会被换掉的附加内容之后，下一轮对不上，只能退回很早的缓存。
        if (selected.Count > 0) messages[^1].Segments.AddRange(TurnToDescriptor(new ChatTurn("user", selected, current.Timestamp), true).Segments);
        BotLog.Info($"[AiChat] 本轮携带图片 {selected.Count / 2} 张，上限 {limit}，历史图片记忆轮数 0");
        return messages;
    }

    /// <summary>
    /// 图片记忆开启时，选出本次请求里以原图发送的图片，返回 (轮次下标, 片段下标)；本条消息的轮次下标为 history.Count。
    /// <para>
    /// 按时间给用户消息里的图片编号，保留从某个起点开始的所有图片。起点只随图片总数成批前移：
    /// 没有新图时起点不变，已经发过的图片下一轮原样再发，前缀一直能命中；新图把总数推过上限时，
    /// 起点一次前移若干张，前缀只在这时断一次，而不是每轮都把旧图挪到末尾重发。
    /// </para>
    /// <para>最近 ImageMemoryTurns 轮和本条消息的图片一定保留；超出上限时优先本条消息的图片，再取最近的。</para>
    /// </summary>
    internal HashSet<(int Turn, int Part)> SelectInlineImages(IReadOnlyList<ChatTurn> history, ChatTurn current, int limit)
    {
        var slots = new List<(int Turn, int Part)>();
        var required = 0;
        for (var t = 0; t <= history.Count; t++)
        {
            var turn = t == history.Count ? current : history[t];
            if (turn.Role != "user") continue;
            var isRequired = t == history.Count || ShouldIncludeHistoryImages(history, t);
            for (var p = 0; p < turn.Parts.Count; p++)
            {
                if (turn.Parts[p] is not ImagePart) continue;
                slots.Add((t, p));
                if (isRequired) required++;
            }
        }

        var currentCount = slots.Count(slot => slot.Turn == history.Count);
        if (currentCount >= limit)
            return [.. slots.Where(slot => slot.Turn == history.Count).Take(limit)];
        if (required >= limit)
            return [.. slots.Skip(slots.Count - limit)];

        // 每次前移的步长：上限减去记忆轮数，至少 1。上限 4、记忆 1 轮时，每多 3 张新图才断一次前缀。
        var step = Math.Max(1, limit - Math.Max(1, _config.History.ImageMemoryTurns));
        var start = slots.Count <= limit ? 0 : (slots.Count - limit + step - 1) / step * step;
        start = Math.Min(start, slots.Count - required);
        return [.. slots.Skip(start)];
    }

    private bool ShouldIncludeHistoryImages(IReadOnlyList<ChatTurn> history, int index)
    {
        if (_config.History.ImageMemoryTurns <= 0 || history[index].Role != "user") return false;

        var newerUserTurns = 0;
        for (var i = history.Count - 1; i >= index; i--)
        {
            if (history[i].Role != "user") continue;
            if (i == index) return newerUserTurns < _config.History.ImageMemoryTurns;
            newerUserTurns++;
        }

        return false;
    }

    private ChatMessageDescriptor TurnToDescriptor(ChatTurn turn, bool includeImages) =>
        TurnToDescriptor(turn, _ => includeImages, ImagePart.HistoryPlaceholder);

    /// <param name="includeImageAt">按片段下标决定这张图发原图还是占位文字。</param>
    private ChatMessageDescriptor TurnToDescriptor(ChatTurn turn, Func<int, bool> includeImageAt, string placeholder, bool includeAudio = false, bool includeVideo = false)
    {
        if (turn.Role == "assistant")
        {
            var combined = string.Concat(turn.Parts.OfType<TextPart>().Select(p => p.Text));
            return new ChatMessageDescriptor
            {
                Role = "assistant",
                Segments = [new ContentSegment { Kind = SegmentKind.Text, Text = combined }]
            };
        }

        var segments = new List<ContentSegment>();
        for (var index = 0; index < turn.Parts.Count; index++)
        {
            switch (turn.Parts[index])
            {
                case TextPart tp when !string.IsNullOrEmpty(tp.Text):
                    segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = tp.Text });
                    break;

                case ImagePart ip:
                    if (!includeImageAt(index))
                    {
                        segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = placeholder });
                        break;
                    }

                    // 获取 .b64 文件路径（不读取内容）
                    var b64Path = GetB64FilePath(ip.CachePath);
                    if (b64Path is not null)
                    {
                        segments.Add(new ContentSegment { Kind = SegmentKind.Image, B64FilePath = b64Path });
                    }
                    else if (ip.InlineBytes is { Length: > 0 })
                    {
                        // 缓存失败时保留原字节，发送阶段分块编码
                        var mime = MimeGuesser.SniffImageMime(ip.InlineBytes)
                                   ?? (ip.Mime.StartsWith("image/", StringComparison.Ordinal) ? ip.Mime : "image/png");
                        segments.Add(new ContentSegment { Kind = SegmentKind.Image,
                            InlineBytes = ip.InlineBytes, Mime = mime });
                    }
                    else
                    {
                        segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = "[图片读取失败]" });
                    }
                    break;

                case AudioPart audio:
                    var audioPath = includeAudio ? GetB64FilePath(audio.CachePath) : null;
                    if (includeAudio && (audioPath is not null || audio.InlineBytes is { Length: > 0 }))
                    {
                        segments.Add(new ContentSegment { Kind = SegmentKind.Audio, B64FilePath = audioPath,
                            InlineBytes = audio.InlineBytes, AudioFormat = audio.Format, Mime = audio.Mime });
                        if (!string.IsNullOrWhiteSpace(audio.Transcript))
                            segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = $"[平台语音转写：{audio.Transcript}]" });
                    }
                    else segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = audio.Placeholder });
                    break;

                case VideoPart video:
                    var videoPath = includeVideo ? GetB64FilePath(video.CachePath) : null;
                    if (includeVideo && (videoPath is not null || video.InlineBytes is { Length: > 0 }))
                        segments.Add(new ContentSegment { Kind = SegmentKind.Video, B64FilePath = videoPath,
                            InlineBytes = video.InlineBytes, Mime = video.Mime });
                    else segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = VideoPart.Placeholder });
                    break;

                case FileTextPart ft:
                    var truncMark = ft.Truncated ? " (已截断)" : "";
                    segments.Add(new ContentSegment
                    {
                        Kind = SegmentKind.Text,
                        Text = $"[文件: {ft.Name} ({ft.Size} 字节){truncMark}]\n```\n{ft.Excerpt}\n```"
                    });
                    break;

                case FileMetaPart fm:
                    var hashStr = string.IsNullOrEmpty(fm.Sha256) ? "" : $", sha256={fm.Sha256}";
                    segments.Add(new ContentSegment
                    {
                        Kind = SegmentKind.Text,
                        Text = $"[文件: {fm.Name} ({fm.Size} 字节{hashStr}) (二进制内容未加载)]"
                    });
                    break;
            }
        }

        AppendUserTimestamp(segments, turn);

        if (segments.Count == 0)
            segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = "" });

        return new ChatMessageDescriptor { Role = turn.Role, Segments = segments };
    }

    /// <summary>
    /// 从 cachePath 推导 .b64 文件路径。
    /// </summary>
    private static string? GetB64FilePath(string? cachePath)
    {
        if (string.IsNullOrEmpty(cachePath)) return null;
        var dir = Path.GetDirectoryName(cachePath);
        var name = Path.GetFileNameWithoutExtension(cachePath);
        var b64Path = Path.Combine(dir ?? "", name + ".b64");
        return File.Exists(b64Path) ? b64Path : null;
    }

    private OpenAiMessage TurnToMessage(ChatTurn turn, bool includeImages)
    {
        var descriptor = TurnToDescriptor(turn, includeImages);
        return new OpenAiMessage { Role = turn.Role, Content = descriptor };
    }

    private static void AppendUserTimestamp(List<ContentSegment> segments, ChatTurn turn)
    {
        if (turn.Role != "user") return;

        segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = FormatUserTimestamp(turn.Timestamp) });
    }

    private static void AppendUserTimestamp(List<Dictionary<string, object>> contentParts, ChatTurn turn)
    {
        if (turn.Role != "user") return;

        contentParts.Add(new Dictionary<string, object>
        {
            ["type"] = "text",
            ["text"] = FormatUserTimestamp(turn.Timestamp)
        });
    }

    private static string FormatUserTimestamp(long timestamp) =>
        $"[消息时间: {DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime:yyyy-MM-dd HH:mm:ss zzz}]";
}
