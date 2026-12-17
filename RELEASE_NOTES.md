# v1.4.17

此版本使用 **.NET 11** 和 **Runtime Async** 编译，需要运行在 .NET 11 或更新运行时上的 ShiroBot 宿主。

> [!IMPORTANT]
> **升级注意：插件工具改为手动接入。** 其他插件以 `chat.tool.*` 注册的工具（例如 MemePlugin 的 `send_meme`）不再自动提供给模型。升级后请在 Dashboard 的「插件工具」页点击「接入」（或「批量选择接入」）重新添加需要的工具。

## 配置精简

- 从 Dashboard 和默认配置移除 23 个底层调节项，统一使用原来的内置默认值：闲置压缩阈值与保留原文、归档检索条数与字数、文本文件读取与摘录上限及扩展名、引用展开深度、转发单条字数、整个 `tool_use.context`、搜索结果数量、HTTP 重试与正文截断细节、单条记忆字数。
- 旧配置中这些字段和 `[tool_use.context]` 可继续保留，加载时会忽略；新生成或重新序列化的配置不再包含它们。
- 保留模型、提示词、权限、超时、Token 预算、图片/音视频限制、缓存与归档保留天数，以及定时消息防刷屏限制等实际需要调整的选项。
- 移除旧「自定义技能」配置页签，原「AI 技能」页面更名为「自定义Skill」，旧配置中的技能仍可自动迁移。「默认设置」更名为「模型设置」，「常规」更名为「服务商设置」，模型服务商说明明确使用 OpenAI 兼容接口。
- 音频、视频、图片和 HTTP 文件下载大小统一按 MB 显示和填写，支持小数。旧 `max_*_bytes` 配置自动换算为 `max_*_mb`，已有 80 MB 媒体限制保持不变；HTTP 文件下载默认 20 MB，最多 50 MB。
- 旧配置可直接升级，不需要重建 `config.toml`：原服务商、模型、提示词、权限和媒体上限保留；旧技能列表仍可迁移，已移除的底层调节项按内置策略处理。新旧大小字段同时存在时，以 `max_*_mb` 为准。
- 回退到旧版 DLL 时，请一起恢复升级前的 `config.toml` 备份；旧版的 Tavily 密钥字段不接受新版保存的列表格式。

## 多备用模型与 Tavily 密钥

- `default.fallback_model` 支持用逗号或换行填写多个模型（例如 `"provider-model1,provider-model2"`），每个模型重试后仍失败再尝试下一个，自动跳过当前模型、重复项及未注册项。
- `tool_use.tavily.api_key` 使用字符串列表（例如 `["tvly-key1", "tvly-key2"]`），Dashboard 明文显示，输入后按回车添加。旧的单 key 或逗号分隔字符串继续可读。认证失败的 key 持久标记为失效；限流按 `Retry-After` 冷却（默认一分钟），额度耗尽暂停一天，并继续尝试下一个可用 key。
- 密钥状态保存在 `data/tavily-key-state.json`，只记录 SHA-256 指纹，重载和重启后仍会跳过失效 key。更新成新 key 会自动恢复使用；同一个 key 恢复有效后，可删除状态文件并重载插件以重新检查。

## 等待回复提示

- QQModel 群消息等待回复超过 10 秒时，在原消息上添加表情 373；任务完成或取消后移除。快速完成、戳一戳以及不支持该能力的场景不添加。

## 语音和视频输入

- 支持直接发送、引用、合并转发中的语音和视频，以及作为文件上传的音频（含 MP3）和 MP4 / M4V / MOV / WebM 视频。
- 语音通过 `input_audio` 发送：WAV / MP3 直接上传，QQ SILK 在插件内解码为 WAV，OGG / M4A 等格式需要 FFmpeg（`resources.audio_ffmpeg_path`）。视频以 `video_url` 的 Base64 data URL 发送。
- `gemini-` 开头的模型默认开启；其他模型在 `[[models]]` 中设置 `supports_audio = true` / `supports_video = true`。未启用的模型不会报错，和以前一样只收到 `[语音]` / `[视频]` 占位（平台有语音转写时附带转写）。
- `resources.max_audio_mb` 默认 10 MB，`max_audio_seconds` 默认 180 秒，`max_video_mb` 默认 16 MB。大小按 1 MB = 1024 × 1024 换算，旧字节配置继续兼容。音视频原文只随当前请求及其工具轮次发送，历史只保留占位。

## 推理强度

- `[[models]]` 新增可选的 `reasoning_effort`，填写后作为 `reasoning_effort` 发给上游（如 DeepSeek 的 `none` / `low` / `high` / `max`）。默认留空，不发送，由服务商决定。

## 插件工具

- Dashboard 新增「插件工具」页：一键接入单个接口或批量接入，自动避让工具名冲突；可自定义工具名、说明、参数 Schema、提示词、仅管理员和主动回复权限。
- 普通 JSON 接口直接接收参数；`context-v1` 接口另外收到可信会话、`task_id` 和附件。插件工具支持通过 `file_ids` 传入文件，并可返回文件生成当前轮次的 `file_id`，图片会回填给视觉模型。
- `tool_use.max_rounds = 0` 表示工具循环不限轮次，直到任务完成或取消。

## 工具执行模型

- 新增 `tool_use.execution_model`（默认留空，保持原行为）。配置后聊天模型通过 `delegate_tools` 委派任务，执行模型在独立上下文中调用工具，再把结果、来源和文件交回聊天模型回答。
- 两个模型共用本次用户身份、权限、附件和取消信号；执行请求在用量统计中单列为「工具执行」。

## MCP 附件传递

- MCP 服务新增 `file_transfer_url` 和 `admin_only`。配置后可用 `get_input_files` 取聊天附件、`upload_mcp_file` 上传到 MCP 服务，MCP 导出的文件自动成为可发送的 `file_id`。
- `send_file` 支持 `as_audio` 以语音形式发送。
- 附带一个专用 Python 沙盒容器的部署脚本，见 [deploy/python-sandbox](deploy/python-sandbox/README.md)。
