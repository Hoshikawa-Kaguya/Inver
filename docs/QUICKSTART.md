# Inver（逆元）使用与构建指南

**Inver** 是一款跨平台（Windows / Linux / macOS）、多 AI Agent（Antigravity / Claude Code / Codex）工程上下文同步与版本治理工具，由单一自包含 .NET 10 可执行文件提供 **CLI + Terminal.Gui v2 TUI + 内置 stdio MCP Server**。

详细领域术语与完整架构设计见 [GLOSSARY.md](../GLOSSARY.md) 与 [docs/DESIGN.md](./DESIGN.md)。

---

## 核心特性

- **零代码仓库侵入 + 独立孤儿分支隔离**：所有工程上下文存放在独立 Git 基准库中，每个受管工程对应一条完全隔离的孤儿分支（`ctx/<project-id>`），绝不在代码仓内残留未跟踪目录或修改 `.gitignore`。
- **支持自定义 Git 远端与纯本地保密模式**：既可接入任意私有 Git 远端（GitHub / GitLab / Gitea / 自建 SSH）跨设备同步，也可零远端运行纯本地版本快照与 E2EE 凭据管理。
- **四方同步状态机与跨机 Sync Alert**：同步前联检本机代码、代码远端、本机上下文与基准远端；遇漏 `git push` 时可跨机记账告警，回到源设备第一时间拦截提醒并在补推后自动消警。
- **端到端加密凭据（E2EE）与明文防泄漏拦截**：Argon2id + AES-256-GCM 信封加密（绑定工程 ID 与路径 AAD），对接各系统密钥链及无头退路；文档写入与推送前强制扫描拦截明文密钥。
- **内置 13 项治理工具的 stdio MCP Server**：提供低 Token `inver_bootstrap`、定向读取、阶段生命周期与活跃证据收尾硬约束；并支持在启动 Agent 时按单实例 IPC 自动聚焦或拉起独立 Inver TUI 窗口。
- **零 Token 静态体检 + 多 Agent 无头编排**：`inver init` 先本地评估代码体量与清晰度并输出红/黄/绿三级 Token 风险（高风险推荐降级轻量初始化）；通过统一 `IAgentRunner` 托管本机 `agy` / `claude` / `codex` 无头 JSON 流多轮会话。
- **统一可拓展多语言（i18n）**：CLI、TUI、MCP 工具描述、规则提示词块与无头 Agent 提示词全部由内嵌 JSON 语言包（`zh-CN` / `en-US`）与 `ILocalizationService` 统一管理。

---

## 本地构建与单文件发布

前置依赖：`.NET 10 SDK` 与 `git`。

```powershell
# 运行全量单元测试与集成测试
dotnet test Inver.slnx

# 发布 Windows 单文件自包含程序（无需目标机安装 .NET Runtime）
dotnet publish src/Inver.App/Inver.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./artifacts/win-x64

# 发布 Linux / macOS 单文件自包含程序
dotnet publish src/Inver.App/Inver.App.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ./artifacts/linux-x64
dotnet publish src/Inver.App/Inver.App.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -o ./artifacts/osx-arm64
```

### 一键安装与卸载

**Windows（PowerShell）：**

```powershell
# 从本机发布目录安装并自动配置当前用户 PATH
.\scripts\install.ps1 -FromLocal .\artifacts\win-x64

# 卸载（保留基准库与 config.json）
.\scripts\uninstall.ps1
```

**Linux / macOS（POSIX sh）：**

```sh
# 从本机发布目录安装至 ~/.local/bin
./scripts/install.sh --from-local ./artifacts/linux-x64

# 卸载（保留基准库与 config.json）
./scripts/uninstall.sh
```

---

## 快速上手

```powershell
# 1. 初始化本机配置与基准库（可省略 --remote 启用纯本地模式）
inver setup --dev-root D:\DEV --remote git@host:user/inver-vault.git --lang zh-CN

# 2. 检查 git、密钥链与本机 agy / claude / codex 状态
inver doctor

# 3. 挂载全局 AI Agent 规则标记块与 MCP 配置（支持 --lang zh-CN 或 en-US，可随时 inver rules eject 无痕卸载）
inver rules inject --agent all --lang zh-CN

# 4. 扫描并纳管开发根目录下的已有 Git 工程
inver scan
inver project add Projects/MyRepo

# 5. 初始化工程上下文（零 Token 静态体检 + 风险评估 + 无头 Agent 问答，或 project blank 零 Token 空白骨架）
inver init Projects/MyRepo --inspect-only
inver init Projects/MyRepo

# 6. 或从任意外部旧文档目录安全预分类导入（自动拦截疑似明文凭据）
inver import Projects/MyRepo --from D:\Path\To\OldDocs --dry-run
inver import Projects/MyRepo --from D:\Path\To\OldDocs --fast

# 7. 启动全屏 Terminal.Gui v2 交互式 TUI 主控制台
inver
```
