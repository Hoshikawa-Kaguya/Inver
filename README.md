# Inver（逆元）

跨平台（Windows / Linux / macOS）、多 AI Agent（Antigravity / Claude Code / Codex）的工程上下文同步与版本治理工具。

通过单一自包含 .NET 10 可执行文件提供 **CLI + Terminal.Gui v2 交互式 TUI + 内置 stdio MCP Server**，将工程计划、设计笔记、阶段验证证据与端到端加密凭据彻底移出代码仓库，由独立 Git 基准库的隔离孤儿分支统一治理。

## 核心能力

- **零代码仓库侵入**：工程上下文存放在外部基准库裸仓，默认主分支为 `meta`（不创建 `main`/`master`），每个受管工程对应独立孤儿分支（`ctx/<project-id>`）；支持自定义基准远端同步（自动适配 SHA-1 / SHA-256 仓库）与纯本地保密模式。
- **四方同步状态机与跨机 Sync Alert**：同步前联检本机代码、代码远端、本机上下文与基准远端；遇漏推代码支持跨机告警记账并在回源补推后自动消警。
- **端到端加密凭据（E2EE）与明文防泄漏**：Argon2id + AES-256-GCM 信封加密（绑定工程与路径 AAD）、跨平台系统密钥链与无头退路，以及写入/推送前双保险明文密钥拦截。
- **内置 13 项治理工具的 stdio MCP Server**：支持低 Token 启动复原（`inver_bootstrap`）、阶段证据收尾硬约束，以及启动 Agent 时通过单实例 IPC 自动聚焦或拉起独立 TUI 窗口。
- **零 Token 静态体检与多 Agent 无头编排**：`inver init` 自动评估源码体量与清晰度并输出红/黄/绿三级风险（高风险推荐降级轻量初始化）；通过统一 `IAgentRunner` 托管 `agy` / `claude` / `codex` 无头 JSON 流多轮会话。
- **统一可拓展多语言（i18n）**：CLI、TUI、MCP 工具描述、注入规则块与无头提示词均由内嵌 JSON 语言包（`zh-CN` / `en-US`）与 `ILocalizationService` 统一管理。

## 文档导航

- **使用手册与完整 CLI 命令参数参考**：[docs/CLI_MANUAL.md](./docs/CLI_MANUAL.md)
- **快速上手、构建发布与安装脚本**：[docs/QUICKSTART.md](./docs/QUICKSTART.md)
- **完整系统设计蓝图**：[docs/DESIGN.md](./docs/DESIGN.md)
- **领域术语表**：[GLOSSARY.md](./GLOSSARY.md)
- **架构决策记录（ADR）**：[docs/adr/](./docs/adr/)

## 常用构建与验证命令

```powershell
# 全量构建与单元测试 / 集成测试
dotnet test Inver.slnx

# 发布 Windows 自包含单文件可执行程序并安装至当前用户 PATH
dotnet publish src/Inver.App/Inver.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\artifacts\win-x64
.\scripts\install.ps1 -FromLocal .\artifacts\win-x64
```
