using System.Diagnostics;
using System.Text.Json;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Conversation;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.SDK.Abstractions;
using ShiroBot.AiChatPlugin.Tools.Skills;
using ShiroBot.AiChatPlugin.Tools.Web;
using ShiroBot.AiChatPlugin.Resources;
using ShiroBot.AiChatPlugin.Usage;

namespace ShiroBot.AiChatPlugin.Tools;

/// <summary>统一管理工具定义、提示词和调用分发。</summary>
internal sealed class ChatToolRegistry(int maxParallelCalls = 4, int requestAttempts = 3, int retryDelayMs = 300) : IDisposable
{
    /// <summary>本身就是回应的动作：调用过后模型可以不再写文字。</summary>
    internal static readonly HashSet<string> SilentActionTools = new(StringComparer.Ordinal) { "react_message", "poke_user" };

    // 写时复制：技能在页面上修改后会替换 skill 工具，正在进行的对话继续用拿到的那份。
    private volatile Dictionary<string, IChatTool> _tools = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    /// <summary>工具调用轮数的硬上限；多步任务（搜索→读多个页面→执行技能）需要较多轮。</summary>
    internal const int MaxRoundsLimit = 30;
    /// <summary>长任务（模型用 send_message 告知用户后）的轮数硬上限，浏览器操作等需要更多步骤。</summary>
    internal const int LongTaskRoundsLimit = 100;
    /// <summary>一轮内的上下文管理：清理过时工具结果、过长时压缩进度、长任务轮数。</summary>
    public ToolContextOptions ContextOptions { get; set; } = new();
    public bool HasTools => _tools.Count > 0;
    public IEnumerable<string> Names => _tools.Keys;
    /// <summary>只读工具（搜索、网页读取、技能加载等）的名称；它们的结果在历史记录里保留得更完整。</summary>
    public IReadOnlySet<string> ReadOnlyNames(IReadOnlyList<IChatTool>? contextual = null) =>
        _tools.Values.Concat(contextual ?? []).OfType<IReadOnlyChatTool>()
            .Select(tool => tool.Definition.Function.Name).ToHashSet(StringComparer.Ordinal);
    public bool HasReadOnlyTools => _tools.Values.OfType<IReadOnlyChatTool>().Any();
    public string ReadOnlySystemPrompt => string.Join("\n", _tools.Values.OfType<IReadOnlyChatTool>().Select(tool => tool.SystemPrompt)) + (HasReadOnlyTools ? ParallelPrompt : "");
    private const string ParallelPrompt = "\n需要多个互不依赖的查询时，可在同一条回复里发出多个工具调用，系统会并发执行支持并发的调用。有依赖的步骤分轮执行，拿到上一步结果再继续，不要猜测前一步返回值。";
    public string SystemPrompt => string.Join("\n", _tools.Values.Select(tool => tool.SystemPrompt)) + (HasTools ? ParallelPrompt : "");

    public static ChatToolRegistry Create(PluginConfig config, Func<string, CancellationToken, Task<string>>? summarizePage = null,
        IReadOnlyList<SkillDefinition>? skills = null, Func<SkillEnv>? skillEnv = null, TavilyKeyPool? tavilyKeys = null)
    {
        var registry = new ChatToolRegistry(config.ToolUse.MaxParallelCalls, config.Default.RetryOnTimeoutMaxAttempts, config.Default.RetryOnTimeoutDelayMs)
        {
            ContextOptions = new ToolContextOptions(ContextTokens: config.History.MaxTokens)
        };
        if (!config.ToolUse.Enabled) return registry;
        if (config.Skills.Enabled) registry.ReplaceSkills(new SkillTool(skills ?? [], skillEnv?.Invoke()));
        var tavily = config.ToolUse.Tavily;
        if (tavily.ApiKeys.Length > 0)
            registry.Register(new TavilySearchTool(tavily, config.Network.HttpProxy, tavilyKeys));
        if (config.ToolUse.HttpFetch.Enabled)
            registry.Register(new HttpFetchTool(config.ToolUse.HttpFetch, summarizePage, proxy: config.Network.HttpProxy, env: config.Skills.Enabled ? skillEnv : null));
        return registry;
    }

    public void Register(IChatTool tool)
    {
        lock (_gate) _tools = new Dictionary<string, IChatTool>(_tools, StringComparer.Ordinal) { { tool.Definition.Function.Name, tool } };
    }

    /// <summary>换成新的技能快照；没有启用的技能时不提供 skill 工具。</summary>
    public void ReplaceSkills(SkillTool? skills)
    {
        lock (_gate)
        {
            var next = new Dictionary<string, IChatTool>(_tools, StringComparer.Ordinal);
            next.Remove("skill");
            if (skills is { HasSkills: true }) next.Add("skill", skills);
            _tools = next;
        }
    }

    public async Task<string> ChatAsync(OpenAiClient client, ModelEntry model,
        List<OpenAiMessage> messages, int maxRounds, Func<string, Task>? onContent = null, CancellationToken ct = default, IReadOnlyList<IChatTool>? contextualTools = null, bool readOnlyOnly = false, int? maxOutputTokens = null,
        Func<string, IReadOnlySet<string>, string?>? verifyFinal = null, ModelEntry? executionModel = null,
        List<OpenAiMessage>? executionTranscript = null, DownloadedFiles? files = null, ActiveTurns.TurnHandle? activeTurn = null)
    {
        var tools = _tools.Where(pair => !readOnlyOnly || pair.Value is IReadOnlyChatTool)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var tool in contextualTools ?? [])
            if (!readOnlyOnly || tool is IReadOnlyChatTool)
            {
                var name = tool.Definition.Function.Name;
                if (tool is HttpFetchTool && tools.GetValueOrDefault(name) is HttpFetchTool) tools[name] = tool;
                else tools.Add(name, tool);
            }
        if (executionModel is not null && tools.Count > 0)
        {
            using var executor = new ToolExecutionTool(this, client, executionModel, messages, tools, maxRounds,
                readOnlyOnly, maxOutputTokens, verifyFinal, executionTranscript, files, activeTurn);
            ToolExecutionTool.AddInstruction(messages, ToolExecutionTool.DelegationPrompt);
            try
            {
                return await RunAsync(client, model, messages, new(StringComparer.Ordinal) { [ToolExecutionTool.Name] = executor },
                    maxRounds, onContent, ct, false, maxOutputTokens, verifyFinal,
                    new ToolLoopCapture(model), executor, activeTurn).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && executor.MayHaveExecutedTools && ex is not ToolRoundResponseFailedException)
            {
                // Outer streaming/fallback retries rebuild the conversation. Never let them replay delegated actions.
                throw new ToolRoundResponseFailedException(ex);
            }
        }
        return await RunAsync(client, model, messages, tools, maxRounds, onContent, ct, readOnlyOnly, maxOutputTokens, verifyFinal, activeTurn: activeTurn)
            .ConfigureAwait(false);
    }

    /// <summary>工具循环：按轮请求模型、执行工具，直到模型给出最终回答或达到轮数上限。</summary>
    internal async Task<string> RunAsync(OpenAiClient client, ModelEntry model, List<OpenAiMessage> messages,
        Dictionary<string, IChatTool> tools, int maxRounds, Func<string, Task>? onContent, CancellationToken ct,
        bool readOnlyOnly, int? maxOutputTokens, Func<string, IReadOnlySet<string>, string?>? verifyFinal,
        ToolLoopCapture? capture = null, ToolExecutionTool? executor = null, ActiveTurns.TurnHandle? activeTurn = null)
    {
        var unlimited = maxRounds == 0;
        if (!unlimited) maxRounds = Math.Clamp(maxRounds, 1, MaxRoundsLimit);
        var options = ContextOptions;
        // 本轮工具记录从这里开始：之前是 system、历史和本次用户消息，清理和压缩都不碰它们。
        var loopStart = messages.Count;
        var extended = false;
        var calls = new Dictionary<string, int>(StringComparer.Ordinal);
        var definitions = tools.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value.Definition).ToList();
        // 本轮开始前已经占用的上下文：清理和压缩阈值按剩下的空间推算。
        var prefixTokens = messages.Sum(TokenEstimate.Message) + TokenEstimate.Tools(definitions);
        // 长任务进度：模型自己没说时，最多提醒一次让它用 send_message 报一句；已有贴表情提示正在处理。
        var progressTool = options.Enabled ? tools.GetValueOrDefault(SendMessageTool.Name) as SendMessageTool : null;
        var startedAt = Stopwatch.GetTimestamp();
        var nudged = false;
        void AppendSteering()
        {
            if (activeTurn is null) return;
            var notes = activeTurn.DrainSteering();
            if (notes.Count == 0) return;
            // 只追加在末尾，不改动已有前缀，避免破坏前缀缓存。
            messages.Add(new OpenAiMessage
            {
                Role = "system",
                Content = "[程序记录：在你处理当前任务期间，同一会话里收到了新的补充提示（由新请求通过工具注入）。请在不重做已完成步骤的前提下，结合这些补充要求继续完成当前任务]\n" +
                          string.Join("\n", notes.Select(note => $"- {note.From}：{note.Instruction}"))
            });
            BotLog.Info($"[AiChat] 进行中请求 [{activeTurn.Id}] 收到 {notes.Count} 条补充提示词，已追加到末尾。");
        }
        var visiblePrefix = "";
        // 本轮实际执行过的工具，用于核对回复里“已经做了”的说法；纠正最多一次，避免来回拉扯。
        var called = new HashSet<string>(StringComparer.Ordinal);
        var corrected = false;
        async Task<OpenAiResponseMessage> RequestAsync(OpenAiChatRequest request)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    request.Stream = false;
                    // Retry only this model request with the same tool-result transcript.
                    // After a partial stream use a buffered request, so no partial output is accepted.
                    var response = onContent is not null && attempt == 1
                        ? await client.ChatWithToolsIncrementalAsync(model, request, text => onContent(visiblePrefix + text), ct).ConfigureAwait(false)
                        : await client.ChatWithToolsAsync(model, request, ct).ConfigureAwait(false);
                    if (capture is not null && string.IsNullOrWhiteSpace(response.Content) && response.ToolCalls is not { Count: > 0 } &&
                        !called.Overlaps(SilentActionTools)) throw new EmptyUpstreamResponseException();
                    return response;
                }
                catch (UpstreamHttpException ex) when (request.ToolChoice is not null &&
                    (int)ex.StatusCode is 400 or 422 && ex.Message.Contains("tool_choice", StringComparison.OrdinalIgnoreCase))
                {
                    // Some compatible endpoints reject tool_choice. Preserve the tools-off behavior for them.
                    request.ToolChoice = null;
                    request.Tools = null;
                    attempt--;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or TaskCanceledException || capture is not null && ex is EmptyUpstreamResponseException) &&
                    attempt < Math.Clamp(requestAttempts, 1, 5))
                {
                    BotLog.Warning($"[AiChat] 本轮上游响应失败 ({(ex is IncompleteUpstreamResponseException ? ex.Message : ex.GetType().Name)})，保留工具结果重试 {attempt}/{Math.Clamp(requestAttempts, 1, 5)}；不重跑工具。");
                    await Task.Delay(Math.Clamp(retryDelayMs, 100, 10000) * attempt, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException && messages.Any(message => message.Role == "tool"))
                { throw new ToolRoundResponseFailedException(ex); }
            }
        }
        var hasTools = definitions.Count > 0;
        for (var round = 0; unlimited || round <= maxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            // 达到轮次上限时用 tool_choice 禁用调用，同时保留工具定义和缓存前缀。
            var request = new OpenAiChatRequest
            {
                Model = model.Name,
                Messages = messages,
                Tools = hasTools ? definitions : null,
                ToolChoice = hasTools && !unlimited && round == maxRounds ? "none" : null,
                Stream = false,
                MaxCompletionTokens = maxOutputTokens
            };
            // 只推送正文，工具参数在客户端按 index 拼接后交给注册表执行。
            var response = await RequestAsync(request).ConfigureAwait(false);

            if (response.ToolCalls is not { Count: > 0 })
            {
                if (string.IsNullOrWhiteSpace(response.Content))
                {
                    // 贴了表情或戳了人之后不说话也是正常的回应。
                    if (called.Overlaps(SilentActionTools)) return visiblePrefix.TrimEnd();
                    throw new EmptyUpstreamResponseException();
                }
                // 流式时文字已经发出，无法收回，只在非流式回复上核对。
                if (!corrected && onContent is null && (unlimited || round < maxRounds) &&
                    verifyFinal?.Invoke(response.Content, called) is { } correction)
                {
                    corrected = true;
                    BotLog.Warning($"[AiChat] 回复声称已执行操作但没有调用对应工具，要求模型重新处理一次: {correction[..Math.Min(40, correction.Length)]}");
                    messages.Add(new OpenAiMessage { Role = "assistant", Content = response.Content, ReasoningContent = response.ReasoningContent });
                    messages.Add(new OpenAiMessage { Role = "system", Content = correction });
                    continue;
                }
                return visiblePrefix + response.Content;
            }
            if (onContent is not null && !string.IsNullOrEmpty(response.Content))
                visiblePrefix += response.Content + "\n\n";
            if (!unlimited && round == maxRounds)
            {
                foreach (var rejected in response.ToolCalls)
                    BotLog.Warning($"[AiChat] ToolUse 拒绝 {DescribeCall(rejected.Function?.Name ?? "", rejected.Id, model.Name, round + 1)} 原因=工具调用轮数达到上限");
                messages.Add(new OpenAiMessage { Role = "assistant", Content = response.Content ?? "", ToolCalls = response.ToolCalls,
                    ReasoningContent = response.ReasoningContent });
                foreach (var rejected in response.ToolCalls)
                    messages.Add(new OpenAiMessage { Role = "tool", ToolCallId = rejected.Id, Content = "Tool round limit reached. This call was not executed. Answer from the information already obtained; disclose missing or failed fetches." });
                messages.Add(new OpenAiMessage { Role = "system", Content = "本次工具调用已达到上限，不能再请求任何工具。请根据已获取的信息回复；没有获取到的内容请明确说明，不要猜测，不要声称已成功读取失败的页面。" });
                // The endpoint returned tool calls despite the limit. Require a text-only response.
                var finalRequest = new OpenAiChatRequest { Model = model.Name, Messages = messages, MaxCompletionTokens = maxOutputTokens };
                var final = await RequestAsync(finalRequest).ConfigureAwait(false);
                if (final.ToolCalls is { Count: > 0 } || string.IsNullOrWhiteSpace(final.Content))
                    throw new InvalidOperationException("模型在工具耗尽后仍未返回最终回答。");
                return visiblePrefix + final.Content;
            }

            var assistant = new OpenAiMessage
            {
                Role = "assistant", Content = response.Content ?? "", ToolCalls = response.ToolCalls,
                ReasoningContent = response.ReasoningContent
            };
            messages.Add(assistant);
            capture?.Transcript.Add(ToolExecutionTool.Copy(assistant));
            foreach (var call in response.ToolCalls)
                if (call.Function?.Name is { Length: > 0 } calledName) called.Add(calledName);
            activeTurn?.ReportToolRound(round + 1, response.ToolCalls.Select(call => call.Function?.Name ?? ""));
            var results = await ExecuteCallsAsync(response.ToolCalls, tools, calls, model.Name, round + 1, ct, readOnlyOnly).ConfigureAwait(false);
            messages.AddRange(results);
            capture?.Transcript.AddRange(results.Select(message => ToolExecutionTool.Copy(message)));
            capture?.CalledTools.UnionWith(response.ToolCalls.Where(call => tools.ContainsKey(call.Function?.Name ?? ""))
                .Select(call => call.Function!.Name));
            if (executor is not null) called.UnionWith(executor.CalledTools);
            foreach (var source in tools.Values.OfType<IToolAttachments>().Distinct())
            {
                var attachments = source.TakeAttachments();
                if (capture is null) AppendAttachments(messages, attachments);
                else
                {
                    capture.Attachments.AddRange(attachments.Select(message => ToolExecutionTool.Copy(message)));
                    messages.AddRange(attachments.Select(message => ToolExecutionTool.Copy(message, capture.Model)));
                }
            }

            // 如果有新请求通过工具注入了补充提示词，只追加在末尾，不破坏缓存。
            AppendSteering();

            // 最多提醒一次：已经发过进度消息或已经提醒过就不再提醒（开头已有贴表情提示）。
            if (progressTool is not null && !nudged && progressTool.Sent == 0 &&
                options.ProgressNudgeSeconds > 0 && Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromSeconds(options.ProgressNudgeSeconds))
            {
                nudged = true;
                var elapsed = (int)Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                messages.Add(new OpenAiMessage { Role = "system", Content =
                    $"[程序提示] 这个任务已经进行了约 {elapsed} 秒，用户还没收到文字进度。还没做完的话，先调用 send_message 用一句话告诉用户在做什么，然后继续任务；已经可以回答就直接回答。" });
                BotLog.Info($"[AiChat] 工具任务已进行 {elapsed} 秒未报进度，提醒模型发送一次进度消息。");
            }

            // 模型发过进度消息，说明它判断这是耗时任务：放宽本轮轮数上限。
            if (!unlimited && !extended && options.Enabled && called.Contains(SendMessageTool.Name) && options.LongTaskMaxRounds > maxRounds)
            {
                extended = true;
                BotLog.Info($"[AiChat] 模型已告知用户这是耗时任务，本轮轮数上限 {maxRounds} → {options.LongTaskMaxRounds}。");
                maxRounds = options.LongTaskMaxRounds;
            }
            // Delegation results are small; keep every already-sent parent message unchanged.
            if (executor is null) await ManageContextAsync(client, model, messages, loopStart, options, prefixTokens, maxOutputTokens, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("工具调用未返回最终回答。");
    }

    /// <summary>每轮工具执行后：结果过多时批量清除较早的大结果；仍然太长时压缩本轮进度。</summary>
    private static async Task ManageContextAsync(OpenAiClient client, ModelEntry model, List<OpenAiMessage> messages,
        int loopStart, ToolContextOptions options, long prefixTokens, int? maxOutputTokens, CancellationToken ct)
    {
        if (!options.Enabled) return;
        var cleared = ToolContextManager.ClearOldResults(messages, loopStart, options, prefixTokens);
        if (cleared > 0)
            BotLog.Info($"[AiChat] 本轮工具结果过多，已清除较早的结果约 {cleared} token，保留最近 {options.KeepRecentResults} 个。");
        if (!ToolContextManager.NeedsCompaction(messages, loopStart, options, prefixTokens)) return;
        using var _ = Usage.UsageScope.Purpose("tool_compaction");
        await ToolContextManager.CompactAsync(messages, loopStart, async (request, token) =>
        {
            // 独立请求，不带工具，也不推送给用户。
            var response = await client.ChatWithToolsAsync(model, new OpenAiChatRequest
            {
                Model = model.Name, Messages = request, Stream = false, MaxCompletionTokens = maxOutputTokens
            }, token).ConfigureAwait(false);
            return response.Content ?? "";
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 工具读到的图片并进本轮用户消息末尾，不在工具结果后面另起一条用户消息：
    /// 上游常在最后一条用户消息之前留缓存点，另起一条时这个点落在工具结果之后，下一轮对不上，只能退回很早的缓存。
    /// 找不到可以追加的用户消息时仍然单独附加。
    /// </summary>
    internal static void AppendAttachments(List<OpenAiMessage> messages, IReadOnlyList<OpenAiMessage> attachments)
    {
        if (attachments.Count == 0) return;
        var target = messages.LastOrDefault(message => message.Role == "user");
        if (target?.Content is not ChatMessageDescriptor descriptor)
        {
            messages.AddRange(attachments);
            return;
        }
        foreach (var attachment in attachments)
        {
            if (attachment.Content is ChatMessageDescriptor extra) descriptor.Segments.AddRange(extra.Segments);
            else if (attachment.Content is string text) descriptor.Segments.Add(new ContentSegment { Kind = SegmentKind.Text, Text = text });
        }
    }

    /// <summary>Parallel read groups separated by exclusive barriers; results always retain model order.</summary>
    internal async Task<IReadOnlyList<OpenAiMessage>> ExecuteCallsAsync(IReadOnlyList<OpenAiToolCall> batch,
        IReadOnlyDictionary<string, IChatTool> tools, Dictionary<string, int> calls,
        string model, int round, CancellationToken ct, bool readOnlyOnly = false)
    {
        var results = new OpenAiMessage[batch.Count];
        var limit = Math.Clamp(maxParallelCalls, 1, 16);
        using var slots = new SemaphoreSlim(limit, limit);
        bool Parallel(OpenAiToolCall call)
        {
            if (!tools.TryGetValue(call.Function?.Name ?? "", out var tool)) return false;
            try { return tool.IsConcurrencySafe(call.Function?.Arguments ?? "{}"); }
            catch { return false; }
        }
        async Task Run(int index)
        {
            ct.ThrowIfCancellationRequested();
            var call = batch[index];
            var name = call.Function?.Name ?? "";
            var details = DescribeCall(name, call.Id, model, round);
            string result;
            if (!tools.TryGetValue(name, out var tool))
            {
                BotLog.Warning($"[AiChat] ToolUse 拒绝 {details} 原因=未知或未启用的工具");
                result = $"Unknown or disabled tool: {name}.";
            }
            else if (readOnlyOnly && tool is HttpFetchTool && !tool.IsConcurrencySafe(call.Function?.Arguments ?? "{}"))
                result = "Only GET, HEAD and OPTIONS are allowed in this read-only task.";
            else
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                try { ct.ThrowIfCancellationRequested(); result = await ExecuteLoggedAsync(tool, call.Function?.Arguments ?? "{}", details, ct).ConfigureAwait(false); }
                finally { slots.Release(); }
            }
            results[index] = new OpenAiMessage { Role = "tool", ToolCallId = call.Id, Content = result };
        }
        for (var start = 0; start < batch.Count;)
        {
            ct.ThrowIfCancellationRequested();
            if (!Parallel(batch[start])) { await Run(start++).ConfigureAwait(false); continue; }
            var end = start + 1;
            while (end < batch.Count && Parallel(batch[end])) end++;
            // Task.WhenAll drains every started call before cancellation/failure leaves this method.
            await Task.WhenAll(Enumerable.Range(start, end - start).Select(Run)).ConfigureAwait(false);
            start = end;
        }
        return results;
    }

    private static string DescribeCall(string name, string? callId, string model, int round) =>
        $"tool={PluginJson.Serialize(name)} call_id={PluginJson.Serialize(callId)} model={PluginJson.Serialize(model)} round={round}";

    internal static async Task<string> ExecuteLoggedAsync(IChatTool tool, string arguments, string details, CancellationToken ct)
    {
        var trace = Guid.NewGuid().ToString("N")[..8];
        var watch = Stopwatch.StartNew();
        BotLog.Info($"[AiChat] ToolUse 开始 trace={trace} {details}");
        try
        {
            var result = await tool.ExecuteAsync(arguments, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            BotLog.Info($"[AiChat] ToolUse 完成 trace={trace} {details} elapsed_ms={watch.ElapsedMilliseconds} result_chars={result.Length}");
            return result;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            BotLog.Info($"[AiChat] ToolUse 取消 trace={trace} {details} elapsed_ms={watch.ElapsedMilliseconds}");
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            // 不输出完整参数、返回正文或异常消息，避免 URL token、API key 等进入日志。
            BotLog.Warning($"[AiChat] ToolUse 失败 trace={trace} {details} elapsed_ms={watch.ElapsedMilliseconds} error={ex.GetType().Name}" +
                (ex is HttpFetchException fetch ? " " + fetch.Diagnostic : ""));
            return ex is HttpFetchException http ? http.ToolResult : $"Tool execution failed: {tool.Definition.Function.Name}.";
        }
    }

    public void Dispose()
    {
        foreach (var tool in _tools.Values) tool.Dispose();
    }
}
