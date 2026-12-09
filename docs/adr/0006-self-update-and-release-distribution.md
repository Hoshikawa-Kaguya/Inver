---
status: accepted
---

# 裸单文件发布契约、安全原地自更新与纯本地零外联边界

Inver 通过公开 GitHub Releases（`Hoshikawa-Kaguya/Inver`）直接分发 6 平台自包含裸单文件（`inver-<rid>[.exe]`）与统一校验清单 `SHA256SUMS.txt`，内置 `inver update` 与 TUI 更新弹窗复用同一套下载与强校验契约。所有远端下载在替换前均强制校验 `SHA256SUMS.txt` 并试跑新二进制 `--version` 确认可启动且版本号吻合；Windows 端采用同目录重命名旧可执行文件为 `.old.<timestamp>` 再移入新文件（并于下次启动静默清理）的原子切换方案，绕过后台常驻 `inver mcp` 子进程对当前 `inver.exe` 的文件执行锁。后台版本检查由三态配置 `update.autoCheck`（`auto | on | off`）与同级独立缓存 `update-state.json`（24 小时冷却）托管，默认 `auto` 在纯本地保密模式（`VaultMode.Local`）下关闭自动外联，且普通 CLI 与 MCP stdio 输出绝不夹带更新提示；自更新完成后仅以新二进制只读探测已挂载 AI Agent **规则挂载**状态并在 CLI/TUI 中显式提醒，绝不静默改写用户全局 Agent 配置文件。

## Considered Options

- **将发布产物再封装为 `.zip` / `.tar.gz` 压缩包**：Inver 单文件发布已启用 `EnableCompressionInSingleFile=true`，外层二次压缩体积收益微弱，反而增加自更新与跨平台安装脚本（无 `unzip`/`tar` 差异）的解压复杂度和路径遍历防护成本。
- **仅提供版本提示，要求用户手动重新运行 `install.ps1` / `install.sh`**：打断多机日常使用体验，尤其是长期停留于 TUI 的开发者难以在终端内直接完成升级。
- **在 Windows 自更新时拉起外部批处理/PowerShell 脚本等待退出后覆盖**：后台 `inver mcp` 子进程由外部 AI Agent 持有，生命周期不受当前 `inver` 进程控制，等待退出会产生悬挂脚本甚至无限阻塞；而 NTFS 允许重命名正在映射执行的文件，同目录重命名切换无需等待 MCP 退出即可立即生效。
- **使用布尔开关控制自动更新检查并在纯本地模式默认开启**：违背纯本地保密模式用户的“默认不主动外联互联网”预期；三态 `auto | on | off` 既保证纯本地模式默认零外联，又保留显式开启或全局关闭的灵活性。
- **自更新完成后静默自动重写 `GEMINI.md` / `CLAUDE.md` / `AGENTS.md`**：违反 Inver 对外部 AI Agent 全局配置文件仅在开发者显式授权后写入的边界；改为更新后只读探测并在 CLI 与 TUI 顶部横幅 / `Rules` 弹窗中明确提示升级。

## Consequences

- `inver-<rid>[.exe]` 与 `SHA256SUMS.txt` 构成跨版本兼容的发布契约，后续 Release 必须持续产出完整清单以确保旧版本客户端可无缝自更新。
- GitHub API 匿名限流（60 req/h）发生时自动回退至 `releases/latest` 的 `Location` 重定向解析，并支持通过 `--source` 或 `INVER_RELEASE_BASE_URL` 覆写镜像源或本地测试目录。
- 源码开发态（`dotnet run` 或存在 `.deps.json`/`.runtimeconfig.json` 的非单文件目录）与无写权限安装目录将被安全门禁主动阻断，防止误覆盖开发构建产物或系统宿主。
- 替换完成后如旧版 `inver mcp` 仍在运行，Windows 残留的 `.old.<timestamp>` 文件会在下次启动 Inver 时自动静默清理；新版 TUI 启动本地自检即可主动提示需要升级的已挂载规则块。
