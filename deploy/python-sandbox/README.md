# Python 沙盒

一个专用 Docker 容器，2 CPU、1536 MiB RAM、128 PID；20 GiB APFS sparsebundle 为永久环境、永久文件及临时任务提供共享容量上限。MCP 只监听宿主 `127.0.0.1:17863`，通过 Bearer token 认证。

## 永久环境

部署目录为 `/opt/shirobot/python-sandbox`。管理员通过 SSH 维护，以下命令不会受临时任务清理影响：

```sh
cd /opt/shirobot/python-sandbox
/usr/local/bin/python3 manage.py list
/usr/local/bin/python3 manage.py create-env science
/usr/local/bin/python3 manage.py install science numpy pandas matplotlib
```

永久环境存于 `storage/permanent/envs/<名称>`。执行 `run_python` 时传入 `environment = "science"` 使用它。持久文件放在 `storage/permanent/files`，脚本内通过 `/permanent/files` 读取；共用永久包目录为 `storage/permanent/packages`。`/permanent` 在执行容器中只读，管理员脚本的临时维护容器负责写入环境。

## 临时任务与容量

每次 AIChat 请求使用独立任务目录；同一请求的多个工具调用共用文件和 `.packages`。`install_packages` 只写当前任务的临时包目录。任务创建满 86400 秒后清理，检查间隔 30 秒；运行任务在结束后回收。

`config.json` 可调整 `ttl_seconds`、`storage_bytes`（可用预算）、`reserve_bytes`（默认预留 256 MiB）及 `max_file_bytes`（默认 80 MiB）。修改后重启服务：

```sh
launchctl kickstart -k gui/$(id -u)/uk.greepar.shiro-python-sandbox
```

空间紧张时先清理最久未使用的已结束临时任务；永久区永不进入清理列表。永久区占满时执行/上传明确报错。`storage_bytes` 可调低预算；调高物理容量还需扩容 sparsebundle，预算值本身不会扩大磁盘。容器 `/tmp` 使用额外的 64 MiB 内存文件系统。

## AIChat 文件传递

配置 `[[tool_use.mcp.servers]]` 的 `url` 为 `http://127.0.0.1:17863/mcp`、`file_transfer_url` 为 `http://127.0.0.1:17863/files`，两者共用 `headers = ["Authorization: Bearer <token>"]`。设置 `admin_only = false`，访问权限跟随全局 `allow_everyone`，当前部署允许所有人调用沙盒；永久环境仍通过 SSH 管理。建议 MCP 超时 330 秒以容纳 pip，单次脚本最长 300 秒。现有浏览器 MCP 可保留原来的访问配置。

模型使用 `get_input_files` 获取当前或引用消息的附件 `file_id`，再用 `upload_mcp_file`（`server = "python"`）上传；用 `mcp_python_run_python` 处理。`mcp_python_export_file` 自动将结果取回为当前请求内的 `file_id`，`send_file` 可发送文件、图片或 `as_audio = true` 的语音。图片也会附到下一次模型请求。二进制内容通过 HTTP 传送，不塞入模型文本。

临时任务与 `file_id` 均按当前请求隔离；下次对话如需重用附件，应再次获取并上传。执行容器共用临时存储挂载，不提供敌对代码的多租户隔离。

## 验证

```sh
python3 -m unittest discover -s deploy/python-sandbox -p 'test_*.py' -v
dotnet run --project Tests/Verification/Verification.csproj -- --mcp-files-offline
```

宿主上的 `verify_live.py` 验证资源上限、临时 pip、文件往返、只读永久区、超时和过期清理；需要先通过 `manage.py` 创建 `main` 环境、安装 `humanize==4.15.0`，并在永久文件区写入内容为 `permanent-content` 的 `retention-check.txt`。C# 实测入口 `--mcp-files-live /opt/shirobot/python-sandbox/config.json` 检查真实 MCP 到 AIChat 的文件、图片及音频发送回调，不向外部聊天发送测试消息。
