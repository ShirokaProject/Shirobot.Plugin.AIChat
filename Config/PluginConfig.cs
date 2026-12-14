using ShiroBot.SDK.Config;

namespace ShiroBot.AiChatPlugin.Config;

/// <summary>
/// AiChat 插件配置。
/// </summary>
public sealed class PluginConfig
{
    [ConfigField("默认模型、提示词、请求重试和并发设置。", Label = "默认设置")]
    public DefaultSection Default { get; set; } = new();
    [ConfigField("可选的主人提示词文本，默认关闭，不改变实际管理权限。", Label = "主人提示词")]
    public OwnerPromptSection OwnerPrompt { get; set; } = new();
    [ConfigField("配置各服务商的接口地址、密钥和模型自动发现。", Label = "模型服务商")]
    public List<ProviderEntry> Providers { get; set; } = [];
    [ConfigField("手动注册模型及其所属服务商和视觉能力。", Label = "模型列表")]
    public List<ModelEntry> Models { get; set; } = [];
    [ConfigField("对话历史、图片记忆和 compact 摘要设置。", Label = "历史与压缩")]
    public HistorySection History { get; set; } = new();
    [ConfigField("图片、文件、缓存和引用消息的处理限制。", Label = "资源处理")]
    public ResourcesSection Resources { get; set; } = new();
    [ConfigField("长回复折叠、引用回复和使用提示。", Label = "回复行为")]
    public BehaviourSection Behaviour { get; set; } = new();
    [ConfigField("群聊中没有被 @ 时由模型自行决定是否插话，默认关闭。", Label = "群聊主动回复")]
    public ProactiveSection Proactive { get; set; } = new();
    [ConfigField("管理员清空会话和模型切换限制；用户使用范围由宿主路由控制。", Label = "操作权限")]
    public PermissionsSection Permissions { get; set; } = new();
    [ConfigField("全局工具开关及各工具的独立配置。", Label = "工具调用")]
    public ToolUseSection ToolUse { get; set; } = new();
    [ConfigField("按条添加可复用的任务说明；AI 先看名称和用途，需要时调用 skill 加载步骤。", Label = "自定义技能")]
    public CustomSkillSection Skills { get; set; } = new();
    [ConfigField("让其他插件借用这里配置的模型，例如 MemePlugin 的 AI 标注；需要宿主 1.0.3。", Label = "对其他插件开放模型")]
    public PluginApiSection PluginApi { get; set; } = new();
    [ConfigField("模型和搜索请求共用的代理设置；安全网页抓取使用公网直连。", Label = "网络设置")]
    public NetworkSection Network { get; set; } = new();
}

public sealed class DefaultSection
{
    public const string DefaultSharedPromptSuffix = "你正在群聊中对话。用户消息会带有说话者标识（如 [张三/123456]）。请根据说话者区分上下文和指代。闲聊时像群聊成员一样自然、简短地回复；有人认真提问、需要详细说明时可以完整回答。";
    /// <summary>1.4.1 及之前的默认值：一律要求简短，会压住需要详细解答的问题。</summary>
    public const string ShortOnlySharedPromptSuffix = "你正在群聊中对话。用户消息会带有说话者标识（如 [张三/123456]）。请根据说话者区分上下文和指代，像群聊成员一样自然、简短地回复，不要写成大段说明。";
    public const string LegacySharedPromptSuffix = "你正在群聊中对话。用户消息会带有说话者标识（如 [张三/123456]）。请根据说话者区分上下文和指代，像群聊成员一样自然、简短地回复，不要写成大段说明，不要使用Markdown格式，除非用户明确要求。";
    [ConfigField("填写已注册模型名或 provider-model。", Label = "默认模型")]
    public string Model { get; set; } = "gpt-4o-mini";
    /// <summary>对话或历史压缩失败时使用的模型；留空禁用。</summary>
    [ConfigField("对话或历史压缩失败时使用；留空禁用。", Label = "备用模型")]
    public string FallbackModel { get; set; } = "";
    [ConfigField("默认对话的 system prompt。", Label = "默认提示词", Type = "text")]
    public string DefaultPrompt { get; set; } = "你是一个乐于助人的助手。";
    [ConfigField("共享模式额外追加的 system prompt；留空不追加。", Label = "群聊共享提示词补充", Type = "text")]
    public string SharedPromptSuffix { get; set; } = DefaultSharedPromptSuffix;
    /// <summary>单次上游请求的超时秒数。</summary>
    [ConfigField("单次上游请求的超时时间。", Label = "请求超时（秒）", Min = 5)]
    public int TimeoutSeconds { get; set; } = 60;

    internal const int DefaultRetryAttempts = 3;
    internal const int DefaultRetryDelayMs = 1000;

    /// <summary>可重试请求的总尝试次数，包含首次请求。</summary>
    [ConfigField("可重试请求的总尝试次数，包含首次请求。适用于对话、历史压缩、生图和编辑。", Label = "请求最大尝试次数", Min = 1, Max = 5)]
    public int RetryOnTimeoutMaxAttempts { get; set; } = DefaultRetryAttempts;

    /// <summary>重试前的基础等待毫秒数，后续重试线性递增。不在配置文件中暴露，测试可以调小。</summary>
    internal int RetryOnTimeoutDelayMs { get; set; } = DefaultRetryDelayMs;
    [ConfigField("允许同时处理的 AI 请求数量；修改后重载插件生效。", Label = "最大并发请求数", Min = 1)]
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>单次模型请求允许生成的最大输出 token 数。</summary>
    [ConfigField("每次模型请求的最大输出 token 数，适用于普通回复和工具调用轮次；0 表示不限制（不向上游发送该参数，由模型自身上限决定）。", Label = "最大输出 Token", Min = 0)]
    public int MaxOutputTokens { get; set; }

    /// <summary>请求中的 max_completion_tokens；0 或负数时不发送。</summary>
    public int? OutputTokenLimit() => MaxOutputTokens > 0 ? MaxOutputTokens : null;

    [ConfigField("流式请求附带 stream_options.include_usage，让上游返回 token 用量和缓存命中，用于用量统计；上游不支持该参数时关闭。", Label = "流式请求返回用量")]
    public bool StreamUsage { get; set; } = true;

    /// <summary>默认对话模式：single / multi / shared。</summary>
    [ConfigField("single：单次；multi：用户独立多轮；shared：群聊共享。", Label = "默认对话模式", Options = new[] { "single", "multi", "shared" })]
    public string DefaultChatMode { get; set; } = "shared";
}

public sealed class HistorySection
{
    public const string DefaultCompactPrompt =
        "你负责维护聊天机器人在这个会话中的历史摘要。把【已有历史摘要】和【新增对话】合并成更新后的完整摘要，只输出摘要本身，不要回复对话。\n" +
        "按以下分类用简短条目记录，没有内容的分类省略：\n" +
        "人物：每个人的称呼和 ID、身份、偏好、提到的个人信息\n" +
        "事实与约定：已确认的事实、做出的决定、对机器人的要求或设定\n" +
        "进行中：未完成的话题、待办、答应过的事\n" +
        "近期话题：最近聊过的主要内容，每项一句话\n" +
        "保留名字、数字、时间等具体细节，删除寒暄和已经过时的内容。";
    /// <summary>1.4.13 及之前的默认值：摘要总长固定 800 字。现在长度随历史预算放宽，升级时换成 <see cref="DefaultCompactPrompt"/>。</summary>
    public const string FixedLengthCompactPrompt = DefaultCompactPrompt + "总长度控制在 800 字以内。";
    /// <summary>旧版本的默认值，加载时升级为新的结构化记忆提示词。</summary>
    public const string PreviousCompactPrompt = "请用简洁的中文总结以下对话的关键信息和结论，保留重要的事实、决定和上下文。";
    public const string LegacyCompactPrompt = PreviousCompactPrompt + "不要使用Markdown格式。";
    /// <summary>1.4.1 及之前的默认提示词（称为“长期记忆”），升级时换成当前默认值。</summary>
    public const string LongTermMemoryCompactPrompt =
        "你负责维护聊天机器人在这个会话中的长期记忆。把【已有长期记忆】和【新增对话】合并成更新后的完整记忆，只输出记忆本身，不要回复对话。\n" +
        "按以下分类用简短条目记录，没有内容的分类省略：\n" +
        "人物：每个人的称呼和 ID、身份、偏好、提到的个人信息\n" +
        "事实与约定：已确认的事实、做出的决定、对机器人的要求或设定\n" +
        "进行中：未完成的话题、待办、答应过的事\n" +
        "近期话题：最近聊过的主要内容，每项一句话\n" +
        "保留名字、数字、时间等具体细节，删除寒暄和已经过时的内容。总长度控制在 800 字以内。";

    /// <summary>压缩历史时的 system prompt；留空使用默认提示词。</summary>
    [ConfigField("compact 摘要请求的 system prompt；留空使用内置提示词。", Label = "上下文压缩提示词", Type = "text")]
    public string CompactPrompt { get; set; } = DefaultCompactPrompt;
    [ConfigField("生成历史摘要使用的模型名称，可填更便宜的模型；留空使用当前对话的模型。", Label = "上下文压缩模型")]
    public string CompactModel { get; set; } = "";
    /// <summary>
    /// 轮数压缩阈值（每轮包含用户消息和 AI 回复），0 使用默认的 1000 轮安全上限。
    /// 压缩主要由 MaxTokens 控制，不在配置文件中暴露，测试可以调小。
    /// </summary>
    internal int MaxTurns { get; set; }

    /// <summary>
    /// 用于估算何时触发历史压缩的 Token 预算。
    /// </summary>
    [ConfigField("历史估算用量超过此预算的 75% 时，在回复后自动压缩成历史摘要；超过 100% 时在回复前压缩。压缩后保留的原文、分块大小和摘要长度上限按它推算，不要超过聊天模型的上下文窗口。", Label = "历史压缩 Token 预算", Min = 1000)]
    public int MaxTokens { get; set; } = 180000;

    [ConfigField("会话闲置这么多分钟后，如果历史超过“闲置压缩阈值”，就在后台提前压缩。闲置后上游缓存基本已过期，这时压缩不浪费缓存，下次有人说话时请求也更小；0 表示关闭。", Label = "闲置压缩等待（分钟）", Min = 0)]
    public int IdleCompactMinutes { get; set; } = 60;

    [ConfigField("闲置压缩只处理历史估算超过这么多 Token 的会话；超过“历史压缩 Token 预算”的 75% 时，回复后本来就会压缩。", Label = "闲置压缩阈值（Token）", Min = 1000)]
    public int IdleCompactTokens { get; set; } = 80000;

    [ConfigField("闲置压缩后保留的最近原文；比普通压缩多留一些，最近聊过的内容不进摘要。", Label = "闲置压缩保留原文（Token）", Min = 1000)]
    public int IdleCompactKeepTokens { get; set; } = 24000;

    [ConfigField("压缩前把要并入摘要的原文追加到会话归档，模型可以用 search_history 按关键词或日期查回原话；#clear 时一起删除。", Label = "归档压缩前的原文")]
    public bool ArchiveCompacted { get; set; } = true;

    [ConfigField("归档原文保留的天数，超过的每天清理一次；0 表示永久保留。", Label = "归档保留天数", Min = 0)]
    public int ArchiveRetentionDays { get; set; } = 90;

    [ConfigField("search_history 一次最多返回多少条原文；模型不指定条数时也按这个值。", Label = "归档检索最多条数", Min = 1, Max = 200)]
    public int ArchiveSearchMaxResults { get; set; } = 30;

    [ConfigField("search_history 一次返回结果的总字数上限，超出的条目省略；结果在本轮请求末尾，不影响前缀缓存。", Label = "归档检索字数上限", Min = 2000, Max = 200000)]
    public int ArchiveSearchMaxChars { get; set; } = 20000;

    /// <summary>后续请求至少保留原图的最近用户轮次数。0 表示只发送本条消息的图片。</summary>
    [ConfigField("后续请求至少保留最近多少轮用户消息的原图；0 只发本条消息的图片。大于 0 时图片留在原消息位置，更早的图片在总数超过上限时成批移除，前缀缓存不会每轮都断。", Label = "图片记忆轮数", Min = 0)]
    public int ImageMemoryTurns { get; set; } = 0;

    [ConfigField("每次请求最多携带多少张图片，优先本条和引用图片，再取最近历史图片。", Label = "每次请求图片上限", Min = 1, Max = 16)]
    public int MaxImagesPerRequest { get; set; } = 4;

    [ConfigField("群聊中被 @ 或用 #ai 时，附上群里最近多少条消息，帮助理解大家在聊什么；新增上下文随成功对话保存，后续自动去重。优先通过适配器的历史消息接口获取，不支持时使用插件运行期间记录的普通消息。0 表示不附带。", Label = "群聊上下文消息数", Min = 0, Max = 100)]
    public int GroupContextMessages { get; set; }
}

public sealed class ResourcesSection
{
    [ConfigField("语音下载及转换后的单条音频大小上限。", Label = "单条音频大小上限（字节）", Min = 1024)]
    public long MaxAudioBytes { get; set; } = 10 * 1024 * 1024;

    [ConfigField("SILK 解码或 FFmpeg 转换允许的最长时长。", Label = "音频转换时长上限（秒）", Min = 1, Max = 600)]
    public int MaxAudioSeconds { get; set; } = 180;

    [ConfigField("OGG、M4A 等音频转 WAV 使用的 FFmpeg 路径；WAV、MP3 和 QQ SILK 不需要 FFmpeg。", Label = "音频 FFmpeg 路径")]
    public string AudioFfmpegPath { get; set; } = "ffmpeg";

    [ConfigField("下载并上传给模型的单条视频大小上限。", Label = "单条视频大小上限（字节）", Min = 1024)]
    public long MaxVideoBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>单张图片最大字节，超出会被丢弃。</summary>
    [ConfigField("超过大小上限的图片将被丢弃。", Label = "单张图片大小上限（字节）", Min = 1)]
    public long MaxImageBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>读取文本类文件的最大字节。</summary>
    [ConfigField("读取文本类文件的最大字节数。", Label = "文本文件读取上限（字节）", Min = 1)]
    public long MaxInlineTextBytes { get; set; } = 512 * 1024;

    /// <summary>单文件最多塞进 prompt 的字符数（超出截断）。</summary>
    [ConfigField("单个文件写入提示词的最大字符数，超出时截断。", Label = "文件摘录字符上限", Min = 1)]
    public int MaxFileExcerptChars { get; set; } = 16000;

    /// <summary>会被识别为文本类的扩展名。</summary>
    [ConfigField("会作为文本读取的文件扩展名，不包含开头的点。", Label = "文本文件扩展名")]
    public List<string> InlineTextExtensions { get; set; } =
    [
        "txt", "md", "json", "csv", "log", "xml",
        "yml", "yaml", "ini", "toml", "html", "htm",
        "cs", "ts", "js", "py", "go", "rs",
        "java", "kt", "cpp", "c", "h", "hpp",
        "sh", "ps1", "sql", "lua", "rb", "php"
    ];

    /// <summary>资源缓存目录，相对插件目录。不在配置文件中暴露。</summary>
    internal string CacheDir { get; set; } = "data/resource_cache";

    /// <summary>缓存保留天数。小于等于 0 表示不按时间清理。</summary>
    [ConfigField("小于等于 0 表示不按时间清理。", Label = "缓存保留天数")]
    public int CacheMaxAgeDays { get; set; } = 7;

    /// <summary>引用/合并转发递归展开深度。</summary>
    [ConfigField("递归展开引用消息和合并转发的最大层数。", Label = "引用与转发展开深度", Min = 0)]
    public int RecursiveDepth { get; set; } = 3;

    /// <summary>下载图片和文件的 HTTP 超时（秒）。不在配置文件中暴露。</summary>
    internal int DownloadTimeoutSeconds { get; set; } = 60;
}

public sealed class BehaviourSection
{
    [ConfigField("开启后私聊普通消息无需 #ai 即可触发 AI 回复，仍检查使用权限。以 # 或 / 开头的命令不自动回复。", Label = "私聊直接回复")]
    public bool AutoReplyDirectMessages { get; set; }

    [ConfigField("开启后，别人戳机器人时会把这次戳一戳当作对方的一条消息，结合当前会话历史和群聊上下文回应，并写入历史；同一个人 10 秒内连续戳只回应一次。需要适配器上报戳一戳事件。", Label = "被戳一戳时回复")]
    public bool ReplyToNudge { get; set; }

    [ConfigField("收到原消息撤回事件且尚未开始回复时，取消资源处理、排队、模型和工具请求，不再重试或调用备用模型，也不保存这轮历史。已开始流式回复后不取消。需要适配器上报撤回事件。", Label = "撤回时取消请求")]
    public bool CancelOnRecall { get; set; }

    [ConfigField("优先使用官方 Markdown 消息发送 AI 回复；能力不可用或发送失败时回退普通文本。关闭时在对话提示词末尾追加“不要使用markdown”。", Label = "使用 Markdown 发送")]
    public bool UseMarkdown { get; set; }

    [ConfigField("优先使用 QQ 官方私聊流式回复；适配器、聊天场景或上游不支持时回退完整文本。", Label = "使用流式发送")]
    public bool UseStreaming { get; set; }

    /// <summary>AI 回复超过此字符数时使用 QQ 合并转发折叠；小于等于 0 禁用。适用于所有回复模式和主动回复。</summary>
    [ConfigField("QQ 上的 AI 回复超过此字数时收进合并转发聊天记录，适用于所有回复模式和主动回复；0 不折叠。", Label = "长回复折叠字数", Min = 0)]
    public int FoldAboveChars { get; set; } = 400;

    [ConfigField("answer 回答：一问一答整条发送，超长时按“长回复折叠字数”折叠（默认，原来的行为）；chat 聊天：总是像真人一样分几条短消息发送，模型自行决定是否引用回复；auto 自动：模型每次在聊天和解答之间自选，解答时输出完整长内容，超长时收进聊天记录。chat 和 auto 需要模型稳定输出首行标记，小模型建议用 answer。", Label = "回复模式", Options = new[] { "answer", "chat", "auto" })]
    public string ReplyMode { get; set; } = "answer";

    /// <summary>规范化的回复模式：answer、chat 或 auto，无法识别时按 answer。</summary>
    public string ReplyStyle() => ReplyMode?.Trim().ToLowerInvariant() switch
    {
        "chat" or "聊天" => "chat",
        "auto" or "自动" => "auto",
        _ => "answer"
    };

    [ConfigField("聊天模式单次最多发送的消息条数，多出的内容并入最后一条。", Label = "聊天模式最多条数", Min = 1, Max = 10)]
    public int ChatMaxMessages { get; set; } = 3;

    [ConfigField("聊天模式两条消息之间的基础间隔，实际还会按下一条的字数增加模拟打字时间（最多再加 3 秒）；0 表示不等待。", Label = "聊天模式发送间隔（毫秒）", Min = 0, Max = 10000)]
    public int ChatMessageDelayMs { get; set; } = 800;

    [ConfigField("合并转发聊天记录中单条消息的最大字数，超出时按段落和句子拆成多条。", Label = "聊天记录单条字数", Min = 50)]
    public int ForwardNodeMaxChars { get; set; } = 600;

    /// <summary>群聊回复时是否使用引用回复。</summary>
    [ConfigField("在群聊中引用用户原消息回复，折叠消息除外。", Label = "群聊引用回复")]
    public bool ReplyWithQuote { get; set; } = true;

    [ConfigField("群聊回复时 @ 原消息发送者，可与引用回复同时开启；私聊不添加 @。", Label = "@发送者回复")]
    public bool ReplyWithMention { get; set; }
}

public sealed class ProactiveSection
{
    [ConfigField("开启后，白名单群的普通消息先用少量近期文字判断是否接话，不带完整历史、图片或工具；判断沉默就结束，决定接话后再加载完整上下文生成回复。每次判断调用一次模型，接话时另外调用回复模型。", Label = "启用群聊主动回复")]
    public bool Enabled { get; set; }
    [ConfigField("只用于判断是否接话，填写已注册模型名或 provider-model；留空沿用默认回复模型。决定接话后的正式回复仍使用原来的回复模型。", Label = "主动回复判断模型")]
    public string JudgeModel { get; set; } = "";
    [ConfigField("允许主动回复的群号；留空表示不在任何群主动回复。", Label = "主动回复群白名单")]
    public string[] Groups { get; set; } = [];
    [ConfigField("消息里提到这些词（不需要 @）时视为在叫机器人，使用较短的冷却并让模型优先考虑回应，例如机器人的昵称、外号。机器人当前的群昵称/名称始终算作称呼。", Label = "称呼关键词")]
    public string[] Keywords { get; set; } = [];
    [ConfigField("主动插话距机器人上次在本群回复结束（含被 @ 的回复和模型选择沉默）至少间隔的秒数；冷却期间进来的消息会在冷却结束后一起补判，等待超过 2 分钟的不补判。", Label = "主动插话冷却（秒）", Min = 0, Max = 86400)]
    public int CooldownSeconds { get; set; } = 10;
    [ConfigField("主动插话前，自上次判断以来群里至少要有这么多条其他消息，避免冷清时自说自话。", Label = "主动插话最少间隔消息数", Min = 0, Max = 1000)]
    public int MinMessagesBetween { get; set; } = 1;
    [ConfigField("决定接话后，生成正式回复时参考的群聊最近消息条数，优先通过适配器的历史消息接口获取。", Label = "回复参考最近消息数", Min = 1, Max = 100)]
    public int ContextMessages { get; set; } = 20;
    /// <summary>判断是否接话时参考的近期文字消息数。不在配置文件中暴露。</summary>
    internal int JudgeContextMessages { get; set; } = 6;
    /// <summary>
    /// 安静窗口：来消息后随机等这么久，期间有新消息就重新计时，安静下来后把这段时间的新消息一起判断一次。
    /// 不在配置文件中暴露，测试可以调整。
    /// </summary>
    internal int QuietMinSeconds { get; set; } = 3;
    internal int QuietMaxSeconds { get; set; } = 10;
    [ConfigField("没被提到时模型插话的积极程度：off 不主动插话，只在被提到时判断；low 只在有人找它或明显能帮上忙时开口；medium 被问到、有人求助、能补充信息、有好笑的点或能自然接上开放话题时开口；high 除非完全无关都接话。", Label = "活跃度", Options = new[] { "off", "low", "medium", "high" })]
    public string Eagerness { get; set; } = "medium";

    /// <summary>活跃度为 off 时只在被提到时判断。</summary>
    internal bool Interjects => !string.Equals(Eagerness?.Trim(), "off", StringComparison.OrdinalIgnoreCase);
    [ConfigField("自定义没被提到时的插话提示词，填写后代替活跃度对应的内置提示词；没有写 [skip] 时会自动补上“不想说话时只输出 [skip]”。留空使用内置提示词。", Label = "自定义插话提示词", Type = "text")]
    public string Prompt { get; set; } = "";
}

public sealed class PermissionsSection
{
    [ConfigField("仅限制 shared 模式的群聊共享会话：开启后仅机器人所有者或管理员可清空；关闭后群成员均可清空。single/multi 个人会话和私聊会话始终由用户本人清空。", Label = "shared 会话仅管理员可清空")]
    public bool ClearAdminOnly { get; set; } = true;


    /// <summary>这些模型仅 owner/admin 可切换。</summary>
    [ConfigField("填写模型名，不是管理员 ID。管理员身份由 SDK Context.IsAdmin 判断，宿主 owner 自动拥有 admin 权限。", Label = "需要管理员权限的模型")]
    public string[] AdminOnlyModels { get; set; } = [];
}

public sealed class ToolUseSection
{
    [ConfigField("关闭后不向模型发送任何工具定义及工具提示词。", Label = "启用工具调用")]
    public bool Enabled { get; set; } = true;
    [ConfigField("可选的工具执行模型，填写已注册模型名或 provider-model。留空保持当前聊天模型直接调用工具；填写后由聊天模型委派任务，执行模型独立操作工具并返回结果，再由原聊天模型回答。", Label = "工具执行模型")]
    public string ExecutionModel { get; set; } = "";
    /// <summary>每次请求的工具调用轮数上限；0 表示不限。</summary>
    [ConfigField("0 表示不限轮次，直到任务完成或取消；1–30 表示所有工具共用的轮数上限。同一轮可调用多个工具。", Label = "工具调用轮数上限（0 不限）", Min = 0, Max = 30)]
    public int MaxRounds { get; set; } = 8;
    [ConfigField("同一轮可安全并发的工具调用上限；搜索、网页读取、技能加载可以重叠，修改状态的工具按顺序执行。设为 1 时串行。", Label = "工具并发数", Min = 1, Max = 16)]
    public int MaxParallelCalls { get; set; } = 4;
    [ConfigField("OpenAI 兼容生图接口，支持 AI 工具和 #imagegen。", Label = "图片生成")]
    public ImageGenerationSection ImageGen { get; set; } = new();
    [ConfigField("允许模型获取用户头像、按消息 ID 重读原消息及图片，在当前群中真正 @ 用户，在 QQ 上戳一戳用户（每轮最多 2 次），以及给群消息贴表情（每轮最多 3 个）；所有工具共用全局轮数限制。", Label = "会话查询、@、戳一戳与贴表情工具")]
    public bool ConversationTools { get; set; } = true;

    [ConfigField("独立配置 Tavily 搜索工具。", Label = "Tavily 网络搜索")]
    public TavilySection Tavily { get; set; } = new();
    [ConfigField("读取网页和文本直链。", Label = "HTTP 请求")]
    public HttpFetchSection HttpFetch { get; set; } = new();
    [ConfigField("预约消息，到点使用默认模型生成回复并 @ 用户。", Label = "定时消息工具")]
    public TimerToolSection TimerTool { get; set; } = new();
    [ConfigField("让模型自主维护每个会话的记忆本，可选每日自动整理。", Label = "记忆本工具")]
    public MemoryToolSection Memory { get; set; } = new();
    [ConfigField("在插件工具页面手动接入其他插件的服务；未登记的接口不会交给模型。", Label = "插件工具")]
    public PluginToolSection PluginTools { get; set; } = new();
    [ConfigField("⚠️ 让模型调用本机或远程的 MCP 服务，有安全风险，默认关闭。", Label = "MCP 工具")]
    public McpSection Mcp { get; set; } = new();
    [ConfigField("浏览器操作、连续读网页这类多步任务中，清理过时的工具结果、过长时压缩进度，并允许长任务使用更多轮数。", Label = "长任务上下文")]
    public ToolContextSection Context { get; set; } = new();
}

public sealed class ToolContextSection
{
    [ConfigField("关闭后工具结果一直完整保留在本轮请求里，直到轮数用完。", Label = "启用上下文管理")]
    public bool Enabled { get; set; } = true;
    [ConfigField("本轮还没清理的工具结果累计超过这么多字时，清除较早的大结果（浏览器快照、网页正文等），只保留最近几个。", Label = "清理阈值（字）", Min = 1000)]
    public int ClearAfterChars { get; set; } = 60_000;
    [ConfigField("清理时保留最近这么多个工具结果不动。", Label = "保留最近结果数", Min = 1, Max = 20)]
    public int KeepRecentResults { get; set; } = 3;
    [ConfigField("一次能清掉的量少于这么多字时先不清：每次清理都会让此后的前缀缓存失效一次，量太少不划算。", Label = "每次至少清理（字）", Min = 0)]
    public int ClearAtLeastChars { get; set; } = 20_000;
    [ConfigField("清理后本轮工具记录仍超过这么多字时，让模型把已完成的步骤总结成一段再继续；0 表示不压缩。", Label = "压缩阈值（字）", Min = 0)]
    public int CompactAfterChars { get; set; } = 150_000;
    [ConfigField("模型用 send_message 告知用户这是耗时任务后，本轮工具调用轮数上限提高到这个值；普通对话仍按“工具调用轮数上限”。", Label = "长任务轮数上限", Min = 1, Max = 100)]
    public int LongTaskMaxRounds { get; set; } = 60;
}

public sealed class PluginApiSection
{
    [ConfigField("关闭后其他插件不能再借用这里的模型。", Label = "开放模型")]
    public bool Enabled { get; set; } = true;

    [ConfigField("其他插件不指定模型时使用的模型，填写已注册模型名或 provider-model；留空使用默认模型。需要识图时会改用一个支持识图的模型。", Label = "默认模型")]
    public string DefaultModel { get; set; } = "";

    [ConfigField("其他插件可以使用的模型；留空表示全部已注册的模型。", Label = "可用模型")]
    public List<string> Models { get; set; } = [];
}

public sealed class PluginToolSection
{
    [ConfigField("向模型提供手动登记的插件服务；在插件工具页面选择接口，未登记和新发现的接口默认不启用。", Label = "启用插件工具")]
    public bool Enabled { get; set; } = true;

    [ConfigField("主动插话时是否也提供插件工具；默认关闭，避免刷屏。", Label = "主动回复可用")]
    public bool AllowProactive { get; set; }

    [ConfigField("不提供给模型的插件工具名称，例如 send_meme。", Label = "禁用的工具")]
    public List<string> Disabled { get; set; } = [];

    [ConfigField("显式接入的接口，按提供方插件 ID 和完整服务名绑定。也可在插件工具页面维护。", Label = "已接入接口")]
    public List<PluginToolEntry> Entries { get; set; } = [];
}

public sealed class PluginToolEntry
{
    public string ProviderId { get; set; } = "";
    public string Service { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool AdminOnly { get; set; } = true;
    public string Description { get; set; } = "";
    public string Parameters { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool AllowProactive { get; set; }
}

public sealed class McpSection
{
    [ConfigField("⚠️ 风险提示：MCP 工具运行在机器人所在的电脑上或你配置的远程服务上，可能读写文件、执行命令、访问网络或你的账号。群成员可以通过聊天诱导模型调用它们（提示词注入）。只接入你完全信任的 MCP 服务，尽量只开放只读工具，并保持“所有人可用”关闭。", Label = "启用 MCP 工具")]
    public bool Enabled { get; set; }
    [ConfigField("⚠️ 关闭时只有机器人所有者或管理员发起的对话才会向模型提供 MCP 工具；开启后任何能和机器人对话的人都能让模型调用，风险很高。主动插话和定时推送始终不提供 MCP 工具。", Label = "所有人可用")]
    public bool AllowEveryone { get; set; }
    [ConfigField("连接、列出工具和单次调用的超时时间。", Label = "超时（秒）", Min = 5, Max = 600)]
    public int TimeoutSeconds { get; set; } = 60;
    [ConfigField("单次工具结果交给模型的最大字符数，超出部分截断。", Label = "结果最大字符数", Min = 500, Max = 100000)]
    public int MaxResultChars { get; set; } = 8000;
    [ConfigField("MCP 服务列表。stdio 服务填写 command/args，HTTP 服务填写 url。", Label = "MCP 服务")]
    public List<McpServerEntry> Servers { get; set; } = [];
}

public sealed class McpServerEntry
{
    [ConfigField("服务名称，只能用字母、数字、下划线或短横线，会出现在工具名 mcp_<名称>_<工具> 中。", Label = "名称")]
    public string Name { get; set; } = "";
    [ConfigField("关闭后不连接这个服务。", Label = "启用")]
    public bool Enabled { get; set; } = true;
    [ConfigField("stdio 服务启动的命令，建议写绝对路径（从 IDE 或服务启动时 PATH 可能不包含 node/npx）。Windows 上 npx 需写成 command = \"cmd\"，args 以 \"/c\", \"npx\" 开头。", Label = "命令")]
    public string Command { get; set; } = "";
    [ConfigField("命令参数。", Label = "参数")]
    public string[] Args { get; set; } = [];
    [ConfigField("额外的环境变量，每项写成 KEY=VALUE。", Label = "环境变量")]
    public string[] Env { get; set; } = [];
    [ConfigField("进程的工作目录；留空使用宿主的工作目录。", Label = "工作目录")]
    public string WorkingDirectory { get; set; } = "";
    [ConfigField("Streamable HTTP 服务地址；填写后忽略命令。", Label = "URL")]
    public string Url { get; set; } = "";
    [ConfigField("HTTP 请求头，每项写成 \"Name: value\"，例如 \"Authorization: Bearer xxx\"。", Label = "请求头")]
    public string[] Headers { get; set; } = [];
    [ConfigField("可选的 AIChat 文件传输接口，例如 http://127.0.0.1:17863/files；使用同一组请求头认证。开启后自动传递会话标识，并可上传本轮附件及取回 MCP 文件。", Label = "文件传输接口")]
    public string FileTransferUrl { get; set; } = "";
    [ConfigField("仅允许机器人所有者或管理员调用这个服务，即使 MCP 全局允许所有人使用。", Label = "仅管理员")]
    public bool AdminOnly { get; set; }
    [ConfigField("只向模型提供这些工具（MCP 原始工具名）；留空提供全部。建议只放只读工具。", Label = "允许的工具")]
    public string[] AllowedTools { get; set; } = [];
    [ConfigField("独占使用：一个请求第一次调用这个服务的工具后，独占它直到请求结束，其他请求排队，适合浏览器这类有状态的服务；换了人或会话时先关掉多余标签页、回到空白页。auto 表示服务提供 browser_ 开头的工具时开启。", Label = "独占使用", Options = ["auto", "on", "off"])]
    public string Exclusive { get; set; } = "auto";
}

public sealed class TavilySection
{
    /// <summary>留空时不注册网络搜索工具，也不向模型透露该能力。</summary>
    [ConfigField("填写后向模型提供搜索工具；留空不启用。", Label = "Tavily API 密钥", Type = "password")]
    public string ApiKey { get; set; } = "";

    [ConfigField("单次搜索返回的最大结果数。", Label = "搜索结果数量", Min = 1, Max = 5)]
    public int MaxResults { get; set; } = 5;

    [ConfigField("basic：基础搜索；advanced：深度搜索。", Label = "搜索深度", Options = new[] { "basic", "advanced" })]
    public string SearchDepth { get; set; } = "basic";

}

public sealed class NetworkSection
{
    /// <summary>所有上游 HTTP 请求共用的可选 HTTP/HTTPS 代理地址。</summary>
    [ConfigField("模型和搜索请求的 HTTP/HTTPS 代理地址；留空直连。安全网页抓取不使用代理。", Label = "HTTP 代理", Placeholder = "http://127.0.0.1:7890")]
    public string HttpProxy { get; set; } = "";
}

public sealed class HttpFetchSection
{
    [ConfigField("file模式的单个文件下载上限；临时文件由宿主一小时后清理。", Label = "最大文件下载字节数", Min = 1024, Max = 50000000)]
    public int MaxFileBytes { get; set; } = 20_000_000;
    [ConfigField("允许模型通过GET、HEAD、POST、PUT、PATCH、DELETE、OPTIONS访问公网接口和网页，支持请求头及请求体；不会执行页面脚本。", Label = "启用 HTTP 请求")]
    public bool Enabled { get; set; } = true;
    [ConfigField("单次读取超时秒数。", Label = "读取超时秒数", Min = 5, Max = 120)]
    public int TimeoutSeconds { get; set; } = 20;
    [ConfigField("GET/HEAD/OPTIONS 遇到连接失败、超时、DNS 或 TLS 失败、408/429/5xx 时的总尝试次数；写入请求不自动重试。", Label = "临时错误尝试次数", Min = 1, Max = 5)]
    public int RetryAttempts { get; set; } = 3;
    [ConfigField("重试前等待的毫秒数，第 N 次重试等待 N 倍。", Label = "重试间隔毫秒", Min = 0, Max = 10000)]
    public int RetryDelayMs { get; set; } = 800;
    [ConfigField("限制下载体积，超过限制时返回工具错误。", Label = "最大下载字节数", Min = 1024, Max = 2097152)]
    public int MaxBytes { get; set; } = 524288;
    [ConfigField("返回给模型的文本字符数上限，超过时截断。", Label = "最大文本字符数", Min = 100, Max = 40000)]
    public int MaxTextChars { get; set; } = 12000;
    [ConfigField("正文超过最大文本字符数时，通过独立且不带工具的默认模型请求摘要，再返回主对话。摘要失败时截断原文。", Label = "长文本先摘要")]
    public bool SummarizeLongText { get; set; } = true;
    [ConfigField("单次独立摘要的原文输入上限；超出部分不发送给模型。", Label = "摘要输入字符上限", Min = 1000, Max = 100000)]
    public int SummaryInputChars { get; set; } = 40000;
    [ConfigField("将网页中的公网图片 URL 和替代文字返回给模型，不执行脚本，不自动下载图片。", Label = "提取网页图片链接")]
    public bool ExtractImages { get; set; } = true;
}

public sealed class TimerToolSection
{
    [ConfigField("允许模型按用户要求创建定时推送；关闭时已有任务暂停，重新开启后恢复。", Label = "启用定时消息工具")]
    public bool Enabled { get; set; } = true;
    [ConfigField("同一用户在同一会话中最多保留的待推送任务数。", Label = "每用户任务上限", Min = 1, Max = 100)]
    public int MaxPendingPerUser { get; set; } = 20;
    [ConfigField("到点生成提醒时允许使用已启用的 Tavily 和 HTTP 页面读取工具，受全局轮数及各工具次数限制；不允许创建新的定时任务。", Label = "定时推送时允许使用查询工具")]
    public bool UseToolsOnDelivery { get; set; } = true;
    [ConfigField("一次性提醒及重复提醒首次触发允许的最远天数。模型需提供带时区偏移的 ISO 8601 时间。", Label = "最远预约天数", Min = 1, Max = 365)]
    public int MaxDaysAhead { get; set; } = 30;
    [ConfigField("允许模型用 cron 表达式创建重复提醒，并通过工具查看、取消自己的提醒。关闭时工具只接受一次性的 at 和 text，适合工具调用能力较弱的小模型；已有重复任务照常推送，#timer cancel 不受影响。", Label = "允许重复提醒")]
    public bool AllowRepeat { get; set; }
    [ConfigField("重复提醒（cron）相邻两次之间的最小间隔，防止刷屏。", Label = "重复提醒最小间隔（分钟）", Min = 5, Max = 1440)]
    public int MinRepeatIntervalMinutes { get; set; } = 60;
    [ConfigField("单个重复提醒在一天内最多触发的次数，超过的 cron 规则会被拒绝。", Label = "重复提醒每日最多次数", Min = 1, Max = 48)]
    public int MaxRunsPerDay { get; set; } = 4;
    [ConfigField("同一用户在同一会话中最多保留的重复提醒数，计入每用户任务上限。", Label = "每用户重复提醒上限", Min = 0, Max = 100)]
    public int MaxRecurringPerUser { get; set; } = 3;
    [ConfigField("重复提醒没有截止时间或截止时间更晚时，从首次触发起最多持续的天数，到期自动结束。", Label = "重复提醒最长天数", Min = 1, Max = 3650)]
    public int MaxRecurringDays { get; set; } = 90;
    [ConfigField("同一会话（一个群或一个私聊）中所有用户合计最多保留的待推送任务数。", Label = "每会话任务上限", Min = 1, Max = 1000)]
    public int MaxPendingPerConversation { get; set; } = 30;
    [ConfigField("同一会话每天（本地日期）最多推送的定时消息条数，同一分钟合并的推送算一条；超出后一次性提醒标记为已跳过，重复提醒顺延到下一次。计数保存在磁盘，重启后不清零。", Label = "每会话每日推送上限", Min = 1, Max = 1000)]
    public int MaxDeliveriesPerDay { get; set; } = 30;
    [ConfigField("允许模型在群聊中为当前消息里 @ 到的其他成员设置提醒，到点 @ 这些成员。关闭时只能提醒请求者本人，工具定义与原来一致。", Label = "允许提醒其他成员")]
    public bool AllowMentionOthers { get; set; }
    [ConfigField("一次性提醒因停机或暂停超过这么久才轮到推送时不再补发，标记为已错过并保留在 #timer 列表中；重复提醒错过 10 分钟即跳到下一次。", Label = "一次性提醒补发时限（分钟）", Min = 1, Max = 10080)]
    public int MissedGraceMinutes { get; set; } = 60;
}

public sealed class MemoryToolSection
{
    [ConfigField("允许模型通过 memory_note 工具新增、修改、删除当前会话记忆本的条目，历史压缩时也会自动补记长期信息。记忆本内容会附在对话提示词中。shared 模式一个群一本，multi 模式每人一本，single 模式不可用。", Label = "启用记忆本工具")]
    public bool Enabled { get; set; }
    [ConfigField("每天本地时间 0 点用默认模型整理一次所有记忆本：删除过时、重复或无用的条目，合并相近内容。需同时启用记忆本工具。", Label = "每日整理记忆本")]
    public bool DailyReview { get; set; }
    [ConfigField("单个记忆本最多保存的条目数。", Label = "记忆本条目上限", Min = 1, Max = 200)]
    public int MaxEntries { get; set; } = 50;
    [ConfigField("单条记忆的最大字数。", Label = "单条记忆字数上限", Min = 20, Max = 1000)]
    public int MaxEntryChars { get; set; } = 200;
}

public sealed class OwnerPromptSection
{
    [ConfigField("用于聊天认主，按完整真实用户 ID 精确匹配，不授予管理权限。每项可填用户 ID，或填 实例ID/用户ID 限定适配器实例；留空则仅使用宿主主人配置。", Label = "Master 用户 ID")]
    public List<string> MasterIds { get; set; } = [];

    [ConfigField("直接填写主人介绍、QQ 号、机器人框架等文字，原样追加到聊天及定时推送提示词中，不影响实际管理权限；留空不追加。", Label = "主人提示词", Type = "text")]
    public string Template { get; set; } = "";
}

public sealed class ImageGenerationSection
{
    [ConfigField("撤回触发生图的原消息时，取消排队或正在请求的生图任务，并清理等待提示。需要适配器上报撤回事件。", Label = "撤回时取消生图")]
    public bool CancelOnRecall { get; set; } = true;

    [ConfigField("同时控制生图工具和 #imagegen 命令。", Label = "启用生图")]
    public bool Enabled { get; set; }
    [ConfigField("填写已注册模型名或 provider-model。", Label = "生图模型")]
    public string Model { get; set; } = "gpt-image-2.5-sunburst";
    [ConfigField("聊天模型调用生图工具时，按这些规则整理 prompt，例如语言、自然语言或标签格式、默认画风、构图和光影；用户本次明确要求优先。留空沿用内置规则。只指导提示词编写，不直接拼接到生图接口；#imagegen 命令仍原样提交。", Label = "生图提示词编写规则", Type = "text")]
    public string PromptInstructions { get; set; } = "";
    [ConfigField("生图或编辑每次请求的独立超时。", Label = "生图超时（秒）", Min = 30, Max = 1800)]
    public int TimeoutSeconds { get; set; } = 600;
    [ConfigField("发送给 images/generations 的 size。", Label = "图片尺寸")]
    public string Size { get; set; } = "1024x1024";
    [ConfigField("auto、opaque 或 transparent；透明背景需使用 png 或 webp。", Label = "图片背景")]
    public string Background { get; set; } = "auto";
    [ConfigField("png、jpeg、webp 或 gif（需要模型支持动画）。", Label = "图片输出格式")]
    public string OutputFormat { get; set; } = "png";
    [ConfigField("仅控制生成GIF输出，不限制GIF参考图输入。当前服务商未开放GIF输出，默认关闭。", Label = "启用 GIF 输出（实验）")]
    public bool EnableGif { get; set; }
    [ConfigField("GIF 帧数，2–16。仅 GIF 生效。", Label = "GIF 帧数", Min = 2, Max = 16)]
    public int FrameCount { get; set; } = 9;
    [ConfigField("GIF 每帧时长，20–2000毫秒。仅 GIF 生效。", Label = "GIF 每帧时长", Min = 20, Max = 2000)]
    public int FrameDurationMs { get; set; } = 200;

    [ConfigField("仅 jpeg/webp 生效，0–100。", Label = "图片压缩质量", Min = 0, Max = 100)]
    public int OutputCompression { get; set; } = 100;
    [ConfigField("auto、low、medium、high 等，按服务商支持填写。", Label = "图片质量")]
    public string Quality { get; set; } = "auto";
}


public sealed class CustomSkillSection
{
    [ConfigField("关闭时不提供技能目录和 skill 工具。技能本身在 Dashboard 的“AI 技能”页面管理。", Label = "启用自定义技能")]
    public bool Enabled { get; set; } = true;
    [ConfigField("旧版写法，只用于迁移：启动时把这里的技能搬到 data/skills 目录，之后请在 Dashboard 的“AI 技能”页面管理。", Label = "旧版技能列表（已迁移）")]
    public List<CustomSkillEntry> Entries { get; set; } = [];
}

public sealed class CustomSkillEntry
{
    [ConfigField("关闭后 AI 看不到也不能加载这条技能。", Label = "启用")]
    public bool Enabled { get; set; } = true;
    [ConfigField("唯一技能名，例如 image-prompt，可用中文。", Label = "名称")]
    public string Name { get; set; } = "";
    [ConfigField("告诉 AI 什么时候使用，例如：用户要求制作透明背景贴纸时使用。", Label = "用途")]
    public string Description { get; set; } = "";
    [ConfigField("完整说明怎么做、先后步骤、如何选择现有工具及输出要求。", Label = "操作说明", Type = "text")]
    public string Instructions { get; set; } = "";
}
