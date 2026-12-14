# v1.4.16

此版本使用 **.NET 11** 和 **Runtime Async** 编译，需要运行在 .NET 11 或更新运行时上的 ShiroBot 宿主。

> [!IMPORTANT]
> **升级注意：插件工具改为手动接入。** 其他插件以 `chat.tool.*` 注册的工具（例如 MemePlugin 的 `send_meme`）不再自动提供给模型。升级后请在 Dashboard 的「插件工具」页点击「接入」（或「批量选择接入」）重新添加需要的工具。

## 语音和视频输入

- 支持直接发送、引用、合并转发中的语音和视频，以及作为文件上传的音频（含 MP3）和 MP4 / M4V / MOV / WebM 视频。
- 语音通过 `input_audio` 发送：WAV / MP3 直接上传，QQ SILK 在插件内解码为 WAV，OGG / M4A 等格式需要 FFmpeg（`resources.audio_ffmpeg_path`）。视频以 `video_url` 的 Base64 data URL 发送。
- `gemini-` 开头的模型默认开启；其他模型在 `[[models]]` 中设置 `supports_audio = true` / `supports_video = true`。未启用的模型不会报错，和以前一样只收到 `[语音]` / `[视频]` 占位（平台有语音转写时附带转写）。
- 新增 `resources.max_audio_bytes`（默认 10 MiB）、`max_audio_seconds`（默认 180 秒）和 `max_video_bytes`（默认 16 MiB）。音视频原文只随当前请求及其工具轮次发送，历史只保留占位。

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
