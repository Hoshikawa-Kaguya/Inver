# Inver 使用与安装指南

**Inver** 是一款跨平台（Windows / Linux / macOS）、多 AI Agent（Antigravity / Claude Code / Codex）工程上下文同步与版本治理工具，由单一自包含 .NET 10 可执行文件提供 **CLI + Terminal.Gui v2 TUI + 内置 stdio MCP Server**。

详细命令行参数与日常操作见 [docs/CLI_MANUAL.md](./CLI_MANUAL.md)；领域术语与完整架构设计见 [GLOSSARY.md](../GLOSSARY.md) 与 [docs/DESIGN.md](./DESIGN.md)。

---

## 核心特性

- **零代码仓库侵入 + 独立孤儿分支隔离**：所有工程上下文存放在独立 Git 基准库中，默认主分支为 `meta`（维护 `README.md`、`registry.json` 与 `vault.meta.json`，不创建 `main`/`master`），每个受管工程对应一条完全隔离的孤儿分支（`ctx/<project-id>`），绝不在代码仓内残留未跟踪目录或修改 `.gitignore`。
- **支持自定义基准远端与纯本地保密模式**：既可接入任意私有基准远端（GitHub / GitLab / Gitea / 自建 SSH，自动适配 SHA-1 与 SHA-256 仓库）跨设备同步，也可零远端运行纯本地版本快照与 E2EE 凭据管理。
- **四方同步状态机与跨机同步告警**：同步前联检本机代码、代码远端、本机上下文与基准远端；遇漏 `git push` 时可跨机记账告警，回到源设备第一时间拦截提醒并在补推后自动消警。
- **端到端加密凭据（E2EE）与明文防泄漏拦截**：Argon2id + AES-256-GCM 信封加密（绑定工程 ID 与路径 AAD），对接各系统密钥链及无头退路；文档写入与推送前强制扫描拦截明文密钥。
- **内置 13 项治理工具的 stdio MCP Server**：提供低 Token `inver_bootstrap`、定向读取、阶段生命周期与活跃证据收尾硬约束；并支持在启动 Agent 时按单实例 IPC 自动聚焦或拉起独立 Inver TUI 窗口。
- **零 Token 静态体检 + 多 Agent 无头编排**：`inver init` 先本地评估代码体量与清晰度并输出红/黄/绿三级 Token 风险（高风险推荐降级轻量初始化）；通过统一 `IAgentRunner` 托管本机 `agy` / `claude` / `codex` 无头 JSON 流多轮会话。
- **版本检查与安全原地自更新**：内置 `inver update` 与 TUI 更新弹窗（`V`），基于 GitHub Releases 强制校验 `SHA256SUMS.txt`、试跑新二进制并支持 Windows 运行中安全替换，且在 TUI 中自动联动提示已挂载 Agent 规则块升级（`R`）。
- **统一可拓展多语言（i18n）**：CLI、TUI、MCP 工具描述、规则提示词块与无头 Agent 提示词全部由内嵌 JSON 语言包（`zh-CN` / `en-US`）与 `ILocalizationService` 统一管理。

---

## 联网一键安装与初始化（推荐）

官方预编译单文件通过 [GitHub Releases](https://github.com/Hoshikawa-Kaguya/Inver/releases) 分发，覆盖 6 个目标平台：`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`，目标机无需安装 `.NET Runtime`。

脚本会自动完成：**探测平台 → 下载 `SHA256SUMS.txt` 与对应单文件 → 强制校验 SHA-256 → 写入安装目录并配置 `PATH` → 校验 `inver --version`**。

- **全新设备（尚无 `config.json`）**：在交互式终端下会自动询问并串联引导执行 `inver setup` → 可选 `inver rules inject --agent all` → `inver doctor`。
- **已有设备（已存在 `config.json`）**：严格保留原配置，仅完成可执行文件升级或重装。

### Windows（PowerShell）

```powershell
# 安装最新正式版并在全新设备上交互引导初始化
irm https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.ps1 | iex

# 可选：指定版本或跳过初始化引导（例如脚本化部署）
$env:INVER_VERSION = "v0.1.0"; $env:INVER_SKIP_SETUP = "1"; irm https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.ps1 | iex
```

### Linux / macOS（POSIX sh）

```sh
# 安装最新正式版并在全新设备上交互引导初始化
curl -fsSL https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.sh | sh

# 可选：指定版本或跳过初始化引导
curl -fsSL https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.sh | sh -s -- --version v0.1.0 --skip-setup
```

> **macOS 提示**：若不是通过上述 `curl` 脚本安装，而是通过浏览器手动下载单文件并触发 Gatekeeper 拦截，可执行 `xattr -d com.apple.quarantine ~/.local/bin/inver` 解除隔离属性。

### 检查更新与原地升级

```powershell
# 仅检查最新版本与发布说明
inver update --check

# 原地下载、强制校验 SHA-256 并安全替换当前可执行文件
inver update

# 安装指定版本（支持回滚）或尝鲜预发布版
inver update --version v0.1.0
inver update --prerelease
```

### 卸载

卸载仅移除可执行文件与 `PATH` 条目，**保留基准库数据与 `config.json`**（如需一并移除 AI Agent 规则与 MCP 配置，请先运行 `inver rules eject`）：

```powershell
# Windows
.\scripts\uninstall.ps1
```

```sh
# Linux / macOS
./scripts/uninstall.sh
```

---

## 本地构建与离线单文件发布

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

使用本地构建目录离线安装：

```powershell
# Windows
.\scripts\install.ps1 -FromLocal .\artifacts\win-x64
```

```sh
# Linux / macOS
./scripts/install.sh --from-local ./artifacts/linux-x64
```

> **版本号管理**：全仓版本号统一维护在根目录 [Directory.Build.props](../Directory.Build.props) 的 `<Version>` 属性中，编译与发布时会自动同步到全部程序集文件属性、CLI（`--version` / `--help`）、TUI 标题栏与 MCP Server（`serverInfo.version`）。临时构建或 CI 打包时也可直接附加 `-p:Version=0.2.0`（支持预发布标签如 `-p:Version=0.2.0-rc.1`）覆盖版本号而不改文件。

---

## 手动快速上手步骤

如跳过脚本引导，也可随时手动分步初始化：

```powershell
# 1. 初始化本机配置与基准库（可省略 --remote 或加 --local 启用纯本地模式；重复执行安全幂等）
inver setup --dev-root D:\DEV --device-name Desktop-Win --remote git@host:user/inver-vault.git --lang zh-CN

# 2. 检查 git、密钥链、本机 agy / claude / codex 状态与 Inver 版本状态
inver doctor

# 3. 挂载全局 AI Agent 规则标记块与 MCP 配置（支持 --lang zh-CN 或 en-US 原地切换规则语言，可随时 inver rules eject 无痕卸载）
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

> **提示**：
> - `inver setup` 可重复安全执行，不会清空已有基准库与受管工程，只会更新传入参数并检查基准远端连通性；若部分自托管 Git 平台未自动将首次推送的 `meta` 设为默认分支，按提示在平台仓库设置中将默认分支切换为 `meta` 即可。
> - `inver setup --lang` 仅修改 `config.json` 默认语言；如需切换已注入到 `GEMINI.md` / `CLAUDE.md` / `AGENTS.md` 的规则块语言，请运行 `inver rules inject --lang <zh-CN|en-US>`。
> - 全部 CLI 子命令、可选参数、环境变量与 TUI 快捷键请参阅 [docs/CLI_MANUAL.md](./CLI_MANUAL.md)。
