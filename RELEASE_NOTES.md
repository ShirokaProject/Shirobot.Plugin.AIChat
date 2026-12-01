# v1.4.14

此版本使用 **.NET 11** 和 **Runtime Async** 编译，需要运行在 .NET 11 或更新运行时上的 ShiroBot 宿主。

## 闲置压缩

- 会话闲置 `idle_compact_minutes`（默认 60 分钟）后，历史超过 `idle_compact_tokens`（默认 8 万 Token）时在后台提前压缩，保留最近 `idle_compact_keep_tokens`（默认 2.4 万 Token）原文。
- 闲置后上游的前缀缓存基本已经过期，这时压缩不浪费缓存，下次有人说话时请求也更小；对话进行中就不容易碰到压缩阈值。
- 每个会话最后一次对话的时间保存在 `data/conversation-activity.json`，重启后仍能找到闲置的会话。`idle_compact_minutes = 0` 关闭。

## 压缩不再丢原文

- 并入历史摘要之前，原文先追加到会话归档（`data/conversations/*.archive.jsonl`），不再直接删除。
- 新增只读工具 `search_history`：模型可以按关键词或日期范围查回归档里的原话，用户消息附带当时的回复。
- `#clear` 时归档一起删除；超过 `archive_retention_days`（默认 90 天，0 为永久）的内容每天清理一次。`archive_compacted = false` 关闭归档。
- 历史摘要的长度上限随“历史压缩 Token 预算”放宽（预算的 1/60，800–4000 字），180K 预算约 3000 字；旧版固定 800 字的默认提示词自动升级。

## 默认值

- “历史压缩 Token 预算”（`max_tokens`）的默认值改为 180000；已有配置保持原值。

## 图片记忆更省缓存

- `image_memory_turns` 大于 0 时，图片留在原来的消息里，不再每轮挪到请求末尾重发；过期的图片在总数达到“每次请求图片上限”时成批移除，前缀很少变化，每张图基本只发一次。
- `image_memory_turns = 0`（默认）时行为不变。
