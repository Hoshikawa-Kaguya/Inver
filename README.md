# Inver

跨平台（Windows / Linux / macOS）、多 AI Agent（Antigravity / Claude Code / Codex）的工程上下文同步与版本治理工具。

通过单一自包含 .NET 10 可执行文件提供 **CLI + Terminal.Gui v2 交互式 TUI + 内置 stdio MCP Server**，将工程计划、设计笔记、阶段验证证据与端到端加密凭据彻底移出代码仓库，由独立 Git 基准库的隔离孤儿分支统一治理。

## 核心能力

- **零代码仓库侵入**：工程上下文存放在外部基准库裸仓，默认主分支为 `meta`（维护跨设备**工程注册表**，不创建 `main`/`master`），每个**受管工程**对应独立孤儿分支（`ctx/<project-id>`）；支持自定义**基准远端**同步（自动适配 SHA-1 / SHA-256 仓库）与纯本地保密模式。
- **四方同步状态机与跨机同步告警**：同步前联检本机代码、**代码远端**、本机上下文与**基准远端**；遇漏推代码支持跨机**同步告警**记账并在回源补推后自动消警。
- **端到端加密凭据（E2EE）与明文防泄漏**：Argon2id + AES-256-GCM 信封加密（绑定工程与路径 AAD）、跨平台系统密钥链与无头退路，以及写入/推送前双保险明文密钥拦截与三态处置。
- **内置 13 项治理工具的 stdio MCP Server**：支持低 Token 启动复原（`inver_bootstrap`）、阶段证据收尾硬约束，以及启动 Agent 时通过单实例 IPC 自动聚焦或拉起独立 TUI 窗口。
- **零 Token 静态体检与多 Agent 无头编排**：`inver init` 自动评估源码体量与清晰度并输出红/黄/绿三级风险（高风险推荐降级轻量初始化）；通过统一 `IAgentRunner` 托管 `agy` / `claude` / `codex` 无头 JSON 流多轮会话。
- **版本检查与安全原地自更新**：内置 `inver update` 与 TUI 更新弹窗（`V`），支持 GitHub Releases 强制 `SHA256SUMS.txt` 校验、新二进制自检、Windows 进程占锁安全替换、TUI 后台 24 小时冷却检查（纯本地模式默认零外联）及已挂载 Agent 规则块待更新联动提醒。
- **统一可拓展多语言（i18n）**：CLI、TUI、MCP 工具描述、注入规则块与无头提示词均由内嵌 JSON 语言包（`zh-CN` / `en-US`）与 `ILocalizationService` 统一管理。

## 一键安装（推荐）

官方预编译单文件通过 [GitHub Releases](https://github.com/Hoshikawa-Kaguya/Inver/releases) 分发（支持 `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`，目标机无需安装 .NET Runtime）。

安装脚本会自动识别当前平台、下载并强制校验 `SHA256SUMS.txt`、配置 `PATH`；在全新未初始化设备上还会交互引导执行 `inver setup`、`inver rules inject` 与 `inver doctor`（已有配置时自动保留不覆写）。

**Windows（PowerShell）：**

```powershell
irm https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.ps1 | iex
```

**Linux / macOS（POSIX sh）：**

```sh
curl -fsSL https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.sh | sh
```

**后续升级与版本检查：**

```powershell
# 检查最新版本
inver update --check

# 一键校验并原地更新至最新正式版
inver update
```

> 若在 TUI 控制台中使用，发现新版本或已挂载 AI Agent 规则块待更新时会在标题栏与顶部横幅提示：按 `V` 打开版本更新弹窗，按 `R` 升级已挂载规则块。

## 文档导航

- **快速上手、一键安装、本地构建与卸载**：[docs/QUICKSTART.md](./docs/QUICKSTART.md)
- **使用手册与完整 CLI 命令参数参考**：[docs/CLI_MANUAL.md](./docs/CLI_MANUAL.md)
- **完整系统设计蓝图**：[docs/DESIGN.md](./docs/DESIGN.md)
- **领域术语表**：[GLOSSARY.md](./GLOSSARY.md)
- **架构决策记录（ADR）**：[docs/adr/](./docs/adr/)
- **版本变更记录**：[CHANGELOG.md](./CHANGELOG.md)

## 从源码构建与验证

前置依赖：`.NET 10 SDK` 与 `git`。

```powershell
# 全量构建与单元测试 / 集成测试
dotnet test Inver.slnx

# 本地发布 Windows 自包含单文件可执行程序并离线安装
dotnet publish src/Inver.App/Inver.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\artifacts\win-x64
.\scripts\install.ps1 -FromLocal .\artifacts\win-x64
```

## 开源许可证

本项目基于 [MIT License](./LICENSE) 开源。
