# ShiroBot AIChat Plugin

ShiroBot 的 OpenAI-compatible AI 聊天插件。

## 功能

- **模型**：多服务商、多模型，自动拉取模型列表，主模型失败或被上游审核拒绝时切换备用模型等
- **对话**：`single` / `multi` / `shared` 三种模式，群聊共享上下文，主动插话，历史持久化与长对话自动压缩等
- **消息理解**：图片、表情包、语音、视频、文件、引用、合并转发、小程序与分享卡片等
- **工具**：Tavily 搜索、网页读取与 HTTP 请求、文件下载与发送、生成文本文件、生图与改图、定时提醒、记忆本、查看头像与重读消息、@ 群成员等
- **扩展**：自定义技能（Dashboard 管理）、其他插件提供的工具、MCP 服务（有风险，默认关闭）等
- **其他**：前缀缓存优化、用量统计、代理、工具并发执行等

各项配置的说明见插件首次加载时生成的 `config.toml` 注释，每个版本的变化见 [Releases](../../releases)。

语音输入通过 OpenAI 兼容接口的 `input_audio` 发送给模型。名称以 `gemini-` 开头的模型默认开启；其他支持音频的模型在对应 `[[models]]` 中设置 `supports_audio = true`，也可以设为 `false` 关闭。未启用音频的模型不会报错，只收到 `[语音]` 占位（平台有转写时附带转写）。Gemini 官方接口地址为 `https://generativelanguage.googleapis.com/v1beta/openai`，第三方中转需支持转发音频。

支持直接发送、引用和合并转发中的语音，以及作为文件上传的音频。WAV / MP3 直接上传，QQ SILK 自动解码为 WAV；OGG / M4A 等格式需要 FFmpeg（可在 `resources.audio_ffmpeg_path` 指定路径）。单条音频默认最大 10 MiB，转换最长 180 秒；音频原文只随当前请求及其工具轮次发送，后续历史保留语音占位和平台已有转写。

MP3 可作为普通文件上传，包括 QQ 群文件、私聊文件及其他适配器提供的文件资源 ID；消息未提供文件名时，也会识别下载 URL 中的 `.mp3` 扩展名。引用该文件并向机器人提问即可交给模型理解。

视频通过 `video_url` 的 Base64 data URL 上传，支持直接发送、引用、合并转发以及作为文件上传的 MP4 / M4V / MOV / WebM。Gemini 模型默认开启，其他支持视频的模型可设置 `supports_video = true`；上游需支持此扩展格式；未启用视频的模型只收到 `[视频]` 占位。单条视频默认最大 16 MiB，可通过 `resources.max_video_bytes` 调整。视频只随当前请求及工具轮次发送，后续历史保留占位；本功能用于理解音视频并返回文字。

MCP 可通过 `file_transfer_url` 双向传递附件：`get_input_files` 取聊天附件、`upload_mcp_file` 上传沙盒，MCP 导出的文件自动变成当前请求可发送的 `file_id`；`send_file` 支持文件、图片及 `as_audio` 语音。专用 Python 容器、永久环境与临时任务清理见 [部署说明](deploy/python-sandbox/README.md)。

模型可在 `[[models]]` 中设置 `reasoning_effort`（如 DeepSeek 的 `none` / `low` / `high` / `max`），原样作为 `reasoning_effort` 发给上游；默认不发送，由服务商决定。

插件接口在 Dashboard 的「插件工具」页点击「接入」即可添加，也可用「批量选择接入」选择多个接口一次添加，自动使用接口默认设置；需要修改时在已接入列表点击「自定义」。批量接入自动避让工具名冲突，整批校验通过后一次保存，已有接入和未选择的接口不变。开启 `tool_use.plugin_tools` 后才提供给模型。新发现的接口默认不启用；每个接入项绑定提供方插件和完整服务名，可自定义工具名、说明、参数 Schema、提示词和权限。插件工具不限制调用次数；`tool_use.max_rounds = 0` 表示全局工具循环不限轮次，直到任务完成或取消。普通 JSON 接口直接接收参数；`context-v1` 接口另外收到可信会话、`task_id` 和附件，旧 `chat.tool.*` 也可手动接入。

插件工具支持附件：模型参数中的 `file_ids` 由 AIChat 解析为可信文件快照；提供方在响应的 `files` 中返回 `local_path`、`file_name`、`mime`，AIChat 生成当前轮次的 `file_id`，并把图片回填给视觉模型。文件路径不会交给模型。Playground 的 `playground.*` 是仅依赖 SDK 的通用沙盒服务，支持 Shell、Python、永久环境和临时任务回收，无需额外 Python MCP 服务。

可在 Dashboard 设置「工具执行模型」，或填写：

```toml
[tool_use]
execution_model = "" # 留空保持当前模型直接调用工具
# execution_model = "服务商-模型名"
```

配置后，当前聊天模型通过固定的 `delegate_tools` 入口分配任务，执行模型在独立上下文中连续调用原有工具，再把结果、来源、文件 ID 和命令状态交回当前聊天模型生成最终回答。普通聊天可以直接回答。执行过程保留在执行模型的本轮上下文中，长期历史仍只保存最终回答和实际工具执行记录；两个模型共用本次可信用户身份、权限、附件目录和取消信号，定时任务仍只允许只读工具。执行模型未启用的图片、音频或视频输入会替换成明确占位提示；可显示的工具图片仍会交回聊天模型。

两个模型各自保持固定的提示词和工具定义；交接只在主模型消息末尾追加结果与附件，执行模型的清理/压缩不会改写主模型历史。启用此设置时工具定义和提示词会变化一次，此后保持稳定；不同模型的上游缓存分别建立，实际命中由服务商决定。上下文过长时执行模型沿用原来的批量清理/压缩规则。工具执行请求在用量统计中单列为「工具执行」。执行后的模型重试保留已有工具结果，不重跑工具；同一轮中相同委派任务返回已有交接结果。未注册的执行模型会明确报配置错误。

## 安装

在 ShiroBot 的插件市场安装，或从 [Releases](../../releases) 下载 `ShiroBot.AiChatPlugin.dll` 放入宿主的插件目录。

## 对外契约

AIChat 已导出以下 `[PluginContract]`，其他插件可从最终的单文件 DLL 生成调用代码：

| 契约 | 服务名 | 用途 |
| --- | --- | --- |
| `ChatModels.Complete` | `aichat.model.complete` | 借用配置好的模型生成一次回复，支持图片输入 |
| `ChatModels.List` | `aichat.model.list` | 查询开放给插件的模型和默认模型 |
| `ChatTools.Tools` | `chat.tool.*` | 旧版工具契约，需管理员手动登记后才提供给模型 |
| `ChatTools.AfterReply` | `chat.after_reply.*` | 其他插件注册在文字回复后执行的动作 |

## 本地开发

使用 `global.json` 指定的 .NET 11 SDK。`Directory.Build.props` 显式开启 `UseRuntimeAsync` 和编译器 `runtime-async=on`；发布检查会验证最终 DLL 的目标框架和 Runtime Async 方法标记。开发启动脚本及 Rider 启动配置允许 framework-dependent 宿主使用已安装的更新主版本运行时。

```sh
sh scripts/dev.sh --prepare  # 构建插件并准备开发宿主，不启动
sh scripts/dev.sh            # 构建并启动开发宿主
```

## 发布验证

```sh
dotnet publish ShiroBot.AiChatPlugin.csproj -c Release
dotnet run --project Tests/ContractConsumer -c Release -- bin/Release/net11.0/publish/ShiroBot.AiChatPlugin.dll
dotnet run --project Tests/Verification/Verification.csproj -c Release -p:ShiroBotDevelopmentHostEnabled=false -- --execution-model-offline
```

## 许可证

[GPL-3.0-only](LICENSE)
