using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Abstractions;
using ShiroBot.AiChatPlugin.Tools.Images;

namespace ShiroBot.AiChatPlugin;

public sealed partial class AiChatPlugin
{
    internal static async Task<IReadOnlyList<Contracts.ChatToolImage>> ResolvePluginImagesAsync(
        System.Text.Json.Nodes.JsonObject args, ImagePart[] images, int currentCount, CancellationToken ct)
    {
        var ids = args["image_ids"] is System.Text.Json.Nodes.JsonArray selected && selected.Count > 0
            ? selected.Select(node => node?.GetValue<int>() ?? 0).Distinct().ToArray()
            : Enumerable.Range(1, Math.Min(currentCount, images.Length)).ToArray();
        if (ids.Length > 4 || ids.Any(id => id < 1 || id > images.Length))
            throw new ArgumentException("图片编号无效；请选择本轮提供的 1–4 张图片。");
        var result = new List<Contracts.ChatToolImage>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var image = images[id - 1];
            string data;
            if (image.Bytes > 5_000_000) throw new ArgumentException("图片超过保存工具的 5 MB 限制。");
            if (image.InlineBytes is { } bytes) data = Convert.ToBase64String(bytes);
            else if (GetB64FilePath(image.CachePath) is { } path && new FileInfo(path).Length <= 6_700_000)
            {
                var url = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                data = url[(url.IndexOf(',') + 1)..];
            }
            else throw new ArgumentException("图片缓存已失效，请重新发送图片。");
            result.Add(new(id, image.Mime, data));
        }
        return result;
    }

    private readonly SemaphoreSlim _imageGenerationGate = new(1, 1);

    private readonly PendingAiRequests _imageRequests = new(rememberRecalls: true);

    private Task HandleImageGenAsync(MessageEvent message)
    {
        if (!_config.ToolUse.Enabled || !_config.ToolUse.ImageGen.Enabled) return Task.CompletedTask;
        var text = message.GetPlainText().Trim();
        if (text.Length > 9 && !char.IsWhiteSpace(text[9])) return Task.CompletedTask;
        var prompt = text.Length > 9 ? text[9..].Trim() : "";
        if (prompt.Length == 0) return ReplyAsync(message, !message.IsDirect, ImageGenerationCommand.HelpFor(_config.ToolUse.ImageGen.EnableGif));
        (string Prompt, ImageGenerationOptions Options) parsed;
        try { parsed = ImageGenerationCommand.Parse(prompt, _config.ToolUse.ImageGen); }
        catch (Exception ex) when (ex is ArgumentException or ImageGenerationException)
        { return ReplyAsync(message, !message.IsDirect, ex.Message + "\n" + ImageGenerationCommand.HelpFor(_config.ToolUse.ImageGen.EnableGif)); }
        var result = QueueImageGeneration(message, parsed.Prompt, parsed.Options);
        return string.IsNullOrEmpty(result) || result == ImageJobQueued ? Task.CompletedTask : ReplyAsync(message, !message.IsDirect, result);
    }

    private const string ImageJobQueued = "生图任务已提交后台，完成后会单独发送图片。请勿声称已经生成成功；其他聊天可以继续。";

    internal ImageGenerationTool CreateImageGenerationTool(MessageEvent message, ImagePart[] historyImages,
        string imageCatalog, ConversationKey? conversationKey = null, DownloadedFiles? downloads = null)
        => new((prompt, options, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(QueueImageGeneration(message, prompt, options, conversationKey: conversationKey));
        }, (ids, prompt, options, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (ids.Any(id => id > historyImages.Length)) return Task.FromResult("历史图片编号不存在，请用户重新附图。");
            return Task.FromResult(QueueImageGeneration(message, prompt, options,
                ids.Select(id => historyImages[id - 1]).ToArray(), conversationKey));
        }, imageCatalog, _config.ToolUse.ImageGen.PromptInstructions, downloads is null ? null : async (ids, prompt, options, token) =>
        {
            try
            {
                var references = await downloads.ImagesAsync(ids, token).ConfigureAwait(false);
                return QueueImageGeneration(message, prompt, options, references, conversationKey);
            }
            catch (ArgumentException ex) { return ex.Message; }
        }, enableGif: _config.ToolUse.ImageGen.EnableGif);

    private string QueueImageGeneration(MessageEvent message, string prompt, ImageGenerationOptions options, IReadOnlyList<ImagePart>? references = null, ConversationKey? conversationKey = null)
    {
        if (!_config.ToolUse.Enabled || !_config.ToolUse.ImageGen.Enabled) return "";
        try { ImageGenerationClient.ValidateOptions(options.Resolve(_config.ToolUse.ImageGen)); }
        catch (ImageGenerationException ex) { return ex.Message; }
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32000) return "生图提示词不能为空，且最多 32000 字符。";
        PendingAiRequest pending;
        try { pending = _imageRequests.Register(message); }
        catch (InvalidOperationException) { return "这条消息已有生图任务，请等待完成。"; }
        if (pending.Token.IsCancellationRequested)
        {
            pending.Dispose();
            return "原消息已撤回，生图任务已取消。";
        }
        try
        {
            _ = Context.Lifetime.Run(async stopping =>
            {
                using (pending)
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, pending.Token))
                {
                    try
                    {
                        using var instance = string.IsNullOrWhiteSpace(message.InstanceId) ? null : Context.UseInstance(message.InstanceId);
                        // Downloads are part of the background job, not the chat turn or adapter dispatch.
                        var parts = await new ResourceCollector(Context, _fetcher, _cache, _config.Resources)
                            .CollectAsync(message, stop.Token).ConfigureAwait(false);
                        var result = await GenerateAndSendImageAsync(message, prompt, pending, stop.Token, options,
                            [.. parts.OfType<ImagePart>(), .. references ?? []], conversationKey).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(result) && result != "图片已生成并发送。" && pending.TryBeginReply())
                            await ReplyAsync(message, !message.IsDirect, result).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    { BotLog.Info("[AiChat] 生图任务已取消，停止等待上游结果。"); }
                    catch (Exception ex)
                    {
                        BotLog.Warning($"[AiChat] 后台生图失败：{ex.GetType().Name}");
                        if (!stop.IsCancellationRequested && pending.TryBeginReply())
                            await ReplyAsync(message, !message.IsDirect, "生图任务失败，请重新附图或检查接口。").ConfigureAwait(false);
                    }
                }
            });
        }
        catch { pending.Dispose(); throw; }
        return ImageJobQueued;
    }

    private async Task<string> GenerateAndSendImageAsync(MessageEvent message, string prompt, PendingAiRequest pending, CancellationToken ct, ImageGenerationOptions? options = null, IReadOnlyList<ImagePart>? images = null, ConversationKey? conversationKey = null)
    {
        var defaults = _config.ToolUse.ImageGen;
        var config = (options ?? new()).Resolve(defaults);
        if (!_config.ToolUse.Enabled || !config.Enabled) return "";
        if (prompt.Length > 32000) return "生图提示词不能超过 32000 字符。";
        var model = ResolveModel(config.Model);
        if (model is null) return "请先配置已注册的生图模型。";
        var provider = _config.Providers.FirstOrDefault(p => string.Equals(p.Name, model.Provider, StringComparison.OrdinalIgnoreCase));
        var url = provider?.BaseUrl ?? model.BaseUrl;
        var key = provider?.ApiKey ?? model.ApiKey;
        if (string.IsNullOrWhiteSpace(url)) return "生图模型的接口地址未配置。";
        await _imageGenerationGate.WaitAsync(ct).ConfigureAwait(false);
        Func<Task>? clear = null;
        IDisposable? instance = null;
        try
        {
            instance = string.IsNullOrWhiteSpace(message.InstanceId) ? null : Context.UseInstance(message.InstanceId);
            if (images?.Count > 4) return "一次最多编辑 4 张参考图片，请减少附图数量。";
            var inputs = new List<ImageGenerationInput>();
            foreach (var part in images ?? [])
            {
                byte[] bytes;
                if (part.InlineBytes is { Length: > 0 } inline) bytes = inline;
                else if (GetB64FilePath(part.CachePath) is { } path)
                {
                    if (new FileInfo(path).Length > 28_000_000) return "参考图片过大。";
                    var data = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                    bytes = Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);
                }
                else return "参考图片已失效，请重新附图。";
                if (bytes.Length > 20_000_000) return "参考图片过大。";
                try { inputs.Add(ReferenceImage.Normalize(bytes)); }
                catch (ArgumentException ex) { return ex.Message; }
            }
            clear = await ShowImageGenerationProgressAsync(message, ct).ConfigureAwait(false);
            var image = await ImageGenerationClient.GenerateAsync(url, key ?? "", model.Name, prompt, config,
                _config.Network.HttpProxy, ct, inputs, maxAttempts: _config.Default.RetryOnTimeoutMaxAttempts,
                retryDelayMs: _config.Default.RetryOnTimeoutDelayMs).ConfigureAwait(false);
            inputs.Clear();
            ct.ThrowIfCancellationRequested();
            if (!pending.TryBeginReply()) throw new OperationCanceledException(ct);
            var directory = Context.CreateTempDirectory(TimeSpan.FromHours(1));
            var outputMime = MimeGuesser.SniffImageMime(image) ?? "image/png";
            var outputPath = Path.Combine(directory.Path, "generated" + MimeGuesser.ExtensionForMime(outputMime));
            await File.WriteAllBytesAsync(outputPath, image, ct).ConfigureAwait(false);
            var imageLength = image.Length;
            string? cachedImage = null;
            if (conversationKey is not null)
            {
                try { cachedImage = await _cache.StoreAsync(image, MimeGuesser.ExtensionForMime(outputMime), outputMime).ConfigureAwait(false); }
                catch (Exception ex) { BotLog.Warning($"[AiChat] 缓存生成图片失败：{ex.GetType().Name}"); }
            }
            // Uploading through Milky can wait on the network. Only the file and
            // cache reference are needed from here, not the full generated image.
            image = [];
            images = null;
            try
            {
                var sent = await Context.Message.SendMessageAsync(message.Channel,
                    [new ImageSegment(new Uri(Path.GetFullPath(outputPath)).AbsoluteUri) { FileName = Path.GetFileName(outputPath) }], ct).ConfigureAwait(false);
                if (!sent.IsSuccess)
                {
                    BotLog.Warning($"[AiChat] 生图已完成但发送失败，原图暂存：{outputPath}");
                    return "图片已生成，但发送失败；原图已暂存一小时，请管理员检查适配器上传。";
                }
                if (conversationKey is { } historyKey)
                {
                    try
                    {
                        if (cachedImage is not null)
                        {
                            var state = await _conversations.AcquireAsync(historyKey, ct).ConfigureAwait(false);
                            try
                            {
                                state.Turns.Add(new ChatTurn("assistant", [new TextPart(ImagePart.GeneratedRecord(prompt)),
                                    new ImagePart(cachedImage, outputMime, imageLength)], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                                await _conversations.RewriteAsync(state).ConfigureAwait(false);
                            }
                            finally { _conversations.Release(historyKey); }
                        }
                    }
                    catch (Exception ex) { BotLog.Warning($"[AiChat] 保存生成图片上下文失败：{ex.GetType().Name}"); }
                }
                try { File.Delete(outputPath); }
                catch (Exception ex) { BotLog.Warning($"[AiChat] 清理已发送图片失败：{ex.GetType().Name}，宿主会自动过期清理。"); }
                return "图片已生成并发送。";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                BotLog.Warning($"[AiChat] 生图上传失败：{ex.GetType().Name}，原图暂存：{outputPath}");
                return "图片已生成，但上传失败；原图已暂存一小时，请管理员检查适配器上传。";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return "生成图片超时，请稍后重新尝试。"; }
        catch (ImageGenerationException ex)
        {
            BotLog.Warning($"[AiChat] {ex.Message}");
            return ex.Message;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"[AiChat] 生图失败：{ex.GetType().Name}");
            return "生成图片失败，请检查生图接口、模型和图片返回格式。";
        }
        finally
        {
            if (clear is not null) try { await clear().ConfigureAwait(false); } catch { }
            instance?.Dispose();
            _imageGenerationGate.Release();
        }
    }

    // Platforms whose adapter advertises Unicode reactions but rejected one (e.g. QQ via Milky): skip straight to the next way.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unicodeReactionRejected = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<bool> TryReactAsync(string kind, Func<CancellationToken, Task> react, CancellationToken ct,
        Action<Exception>? failed = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await react(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            BotLog.Warning($"[AiChat] 生图进度{kind}失败，改用下一种方式：{ex.GetType().Name}: {ex.Message}");
            failed?.Invoke(ex);
            return false;
        }
    }

    private async Task<Func<Task>?> ShowImageGenerationProgressAsync(MessageEvent message, CancellationToken ct)
    {
        // 依次尝试通用表情回应、QQ 系统表情，都不行再发一条等待消息；前一种失败不影响后一种。
        // 戳一戳触发的生图没有可回应的原消息，直接发等待消息。
        var service = IsNudgeMessage(message) ? null : Context.GetAdapterExtension<IMessageReactionService>();
        if (service is not null && message.InstanceId is { Length: > 0 } id &&
            !_unicodeReactionRejected.ContainsKey(message.Platform) &&
            service.GetReactionCapabilities(message.Channel).HasFlag(ReactionCapabilities.Unicode))
        {
            var reference = new MessageReference(id, message.Channel, message.MessageId);
            var emoji = new UnicodeReactionEmoji("🎨");
            if (await TryReactAsync("表情回应", token => service.SetReactionAsync(reference, emoji, true, token), ct,
                    // A timeout says nothing about support; an adapter error means this platform refuses the emoji.
                    ex => { if (ex is not OperationCanceledException) _unicodeReactionRejected.TryAdd(message.Platform, 0); })
                .ConfigureAwait(false))
                return async () => { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await service.SetReactionAsync(reference, emoji, false, stop.Token).ConfigureAwait(false); };
        }
        if (!message.IsDirect && !IsNudgeMessage(message) && message.Platform.Equals("qq", StringComparison.OrdinalIgnoreCase) &&
            Context.GetAdapterExtension<IQGroupApi>() is { } qq &&
            await TryReactAsync("QQ 表情回应", token => qq.SendMessageReactionAsync(message.Channel.Id, message.MessageId, "66", true, token), ct).ConfigureAwait(false))
            return async () => { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await qq.SendMessageReactionAsync(message.Channel.Id, message.MessageId, "66", false, stop.Token).ConfigureAwait(false); };
        ct.ThrowIfCancellationRequested();
        var progress = await Context.Message.SendMessageAsync(message.Channel, [new TextSegment("生成图片中...")], ct).ConfigureAwait(false);
        if (!progress.IsSuccess || string.IsNullOrWhiteSpace(progress.MessageId)) return null;
        return async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await Context.Message.DeleteMessageAsync(message.Channel, progress.MessageId, stop.Token).ConfigureAwait(false); }
            catch (Exception ex) { BotLog.Warning($"[AiChat] 撤回生图等待消息失败：{ex.GetType().Name}"); }
        };
    }
}
