# Inver 使用手册与 CLI 命令参考

本手册面向日常使用者，提供 Inver 全部命令行（CLI）子命令、可选参数、环境变量、配置文件、交互式 TUI 快捷键与内置 MCP 工具的完整参考。

相关文档：

- **快速上手与构建安装**：[docs/QUICKSTART.md](./QUICKSTART.md)
- **领域术语表**：[GLOSSARY.md](../GLOSSARY.md)
- **系统架构设计**：[docs/DESIGN.md](./DESIGN.md)

---

## 1. 基本语法与通用约定

```text
inver [全局前置选项] <command> [子命令] [参数与选项]
```

### 1.1 全局前置选项

全局选项必须位于 `<command>` 之前，可按需组合使用：

| 选项 | 取值 | 说明 |
|---|---|---|
| `--lang <code\|auto>` | `zh-CN`、`en-US`、`auto` 及常见别名（如 `zh`、`en`） | 临时覆盖本次运行的界面、CLI、MCP 与默认规则语言，优先级高于 `INVER_LANG` 环境变量与 `config.json`。 |
| `--focus <project>` | 受管工程 ID 或相对路径 | 与无参数启动 `inver` 或 `inver tui` 配合，打开 TUI 后自动聚焦到目标受管工程。 |

语言解析优先级（从高到低）：

1. 命令行前置 `--lang`
2. 环境变量 `INVER_LANG`
3. 本机 `config.json` 的 `language` 字段
4. 操作系统当前区域性（未命中支持列表时回退至 `en-US`）

### 1.2 通用参数格式

- **`<project>` / `<target>`（受管工程标识）**：同时支持以下三种形式：
  - 受管工程 ID（如 `myrepo-a1b2c3`）
  - 相对于**开发根目录（Dev Root）**的相对路径（如 `Projects/MyRepo`，正斜杠或反斜杠均可）
  - 本机代码仓库绝对路径（须位于开发根目录下，例如 `D:\DEV\Projects\MyRepo`）
- **`--agent <alias>`（AI Agent 别名）**：
  - Antigravity：`agy`、`antigravity`、`gemini`
  - Claude Code：`claude`、`claudecode`、`claude-code`
  - Codex：`codex`
  - 在 `inver rules` 中还额外支持 `all` 表示全部内置目标。
- **退出码约定**：
  - `0`：执行成功（或受检状态无阻断错误）
  - `1`：运行期错误、同步阻断、存在未解决冲突、防泄漏拦截或凭据操作失败
  - `2`：未知命令、缺少必填参数或参数格式错误

---

## 2. CLI 命令总览

| 命令 | 核心用途 |
|---|---|
| `inver` / `inver tui` | 启动全屏 `Terminal.Gui v2` 交互式 TUI 主控制台 |
| `inver setup` | 初始化或幂等更新本机配置与基准库（远端同步或纯本地模式） |
| `inver config <list\|get\|set\|reset>` | 查看或修改本机同步授权策略、运行偏好、主题驱动与护栏阈值 |
| `inver doctor` | 检查 `git`、本机配置、基准库、系统密钥链与各 AI Agent 挂载状态 |
| `inver scan` | 扫描开发根目录发现 Git 仓库并标注纳管状态 |
| `inver project <add\|blank\|clone\|move>` | 纳管新工程、创建零 Token 空白上下文骨架、在新机克隆缺失工程或跨目录迁移受管工程 |
| `inver init <target>` | 零 Token 静态体检、风险评估与无头 AI Agent 问答初始化 |
| `inver import <target> --from <dir>` | 从外部旧文档目录安全预分类并导入至工程上下文 |
| `inver status [project]` | 查看全部或单个受管工程的四方同步健康状态与建议操作 |
| `inver pull [project]` | 拉取代码远端与基准远端并将加密凭据解密到本地 |
| `inver push [project]` | 防泄漏校验与过期证据检查后提交并推送工程上下文（满足条件自动消警） |
| `inver sync [project]` | 按四方同步状态机自动执行对齐、拉取、推送或无冲突双向合并 |
| `inver alert <list\|record>` | 查看或记录跨机同步告警（Sync Alert） |
| `inver conflict <list\|resolve\|assist>` | 查看上下文冲突、按策略解决冲突或启动无头 Agent 协助 |
| `inver secret <status\|init\|unlock\|passwd\|list\|add\|rm\|materialize>` | 管理端到端加密凭据（E2EE）、状态查询、密钥链解锁、解密到本地与修改主口令 |
| `inver leak <list\|allow\|skip-local\|revoke>` | 审阅、批准或撤销跨设备**泄漏豁免**与纯本机**本地跳过机密** |
| `inver rules <status\|inject\|eject>` | 检查、幂等注入/跨语言切换或无痕卸载多 Agent 规则块与 MCP 配置 |
| `inver update` | 检查新版本或原地安全下载、校验并更新 Inver 可执行文件 |
| `inver mcp` | 启动内置 stdio MCP Server（提供 13 项上下文治理工具） |
| `inver --version` / `-v` / `version` | 输出 Inver 版本号 |
| `inver --help` / `-h` / `help` | 输出 CLI 简明用法摘要 |

---

## 3. 初始化、环境诊断与 TUI 启动

### 3.1 `inver` / `inver tui`

启动交互式全屏 TUI 主控制台，并开启跨平台单实例 IPC 监听（Windows Named Pipe / Linux 与 macOS Unix Domain Socket）。

```text
inver [--lang <code>] [--focus <project>]
inver tui [--focus <project>]
```

| 选项 | 说明 |
|---|---|
| `--focus <project>` | 启动后自动选中并聚焦到指定受管工程。 |

> **说明**：无参数运行 `inver` 时，若尚未执行 `inver setup` 或标准输入/输出被重定向，将自动回退为打印 CLI 用法摘要。远端同步模式下，TUI 启动后会立即展示本地缓存并在后台自动双向同步基准远端的**工程注册表**（`meta`）与上下文引用（可通过 `sync.autoSyncMetaOnStartup` 关闭；断网自动降级继续使用本地列表）。

### 3.2 `inver setup`

初始化或幂等更新本机配置（`config.json`）与基准库（`repo.git` + `meta` 默认主分支）。

```text
inver setup [--dev-root <path>] [--device-name <name>] [--vault-path <path>] [--remote <git-url> | --local] [--lang <code|auto>]
```

| 选项 | 是否必填 | 默认值 | 说明 |
|---|---|---|---|
| `--dev-root <path>` | 可选 | 已有配置值或交互提示 | 本机开发根目录绝对路径。 |
| `--device-name <name>` | 可选 | 已有配置值或主机名 | 当前设备名称，用于 Git 提交署名与跨机同步告警展示。 |
| `--vault-path <path>` | 可选 | 平台默认应用数据目录 | 自定义基准库本地存储路径。 |
| `--remote <git-url>` | 可选 | 已有配置值或交互提示 | 关联自定义基准远端 Git 地址并启用远端同步模式；支持 SSH/HTTPS，自动通过 `git clone --bare` 适配 SHA-1 与 SHA-256 仓库。 |
| `--local` | 可选 | 关闭 | 启用或切换为纯本地保密模式（移除基准远端关联；与 `--remote` 同时出现时 `--local` 优先）。 |
| `--lang <code\|auto>` | 可选 | 保留既有设置（新装为 `auto`） | 更新 `config.json` 的默认语言。仅影响运行默认语言，**不会**直接改写已注入的 `GEMINI.md` 等规则文件（改写规则块请使用 `inver rules inject`）。 |

**重复执行与幂等性说明**：

- 重复执行 `inver setup` 安全且幂等：保留既有 `DeviceId`、已启用工程白名单、限制配置、基准库历史及所有 `ctx/*` 工程上下文分支，仅更新本次显式传入的参数。
- 远端同步模式下每次会执行 `git fetch origin --prune` 校验远端连通性，若 `meta` 分支尚未推送至远端则自动补推。
- 基准库不创建 `main` 或 `master` 分支，以 `meta` 作为唯一默认主分支并在其中维护 `README.md`、`registry.json` 与 `vault.meta.json`。若自托管 Git 平台在首次推送 `meta` 后未自动绑定默认分支，`inver setup` 会通过 `ls-remote --symref` 探测并给出平台设置提示。
- 若本地曾残留“无任何远端引用且无任何 `ctx/*` 分支”的空裸仓且与基准远端对象哈希算法不匹配（例如本地 SHA-1 对远端 SHA-256），`inver setup` 会自动安全重建本地空裸仓以匹配远端。

示例：

```powershell
# 首次初始化（关联远端同步）
inver setup --dev-root D:\DEV --device-name Desktop-Win --remote git@github.com:user/inver-vault.git --lang zh-CN

# 纯本地保密模式初始化
inver setup --dev-root D:\DEV --device-name Offline-Workstation --local

# 仅切换默认语言与设备名（保留其他配置与已有基准库）
inver setup --device-name Studio-PC --lang en-US
```

### 3.3 `inver doctor`

检查运行环境与挂载健康度，无专属参数（可配合全局前置 `--lang`）。

```text
inver doctor
```

检查项目：

1. `git` 可执行文件与版本号
2. 本机 `config.json` 有效性、设备名、运行模式与语言配置
3. 开发根目录与基准库裸仓路径存在性
4. 跨平台系统密钥链后端（Windows Credential Manager / macOS Keychain / Linux Secret Service 或无头退路）
5. 本机 `agy`、`claude`、`codex` CLI 可用性，以及对应全局规则块版本/语言、MCP 注册状态与 MCP `command` 路径可用性（若指向已删除或不可达路径则发出警告并提示用 `inver rules inject` 修复）
6. Inver 版本与更新状态（3 秒短超时探针；纯本地保密模式按默认策略跳过外联，离线或超时温和跳过，绝不导致 `doctor` 返回非零退出码）

### 3.4 `inver update`

从官方 GitHub Releases（或自定义镜像/本地目录源）检查新版本，或安全下载、强制校验 `SHA256SUMS.txt`、试跑新二进制 `--version` 验证后原地替换当前可执行文件。

```text
inver update [--check] [--version <x.y.z>] [--prerelease] [--source <url-or-dir>] [-y|--yes] [--json]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `--check` | 关闭 | 仅检查版本并展示当前版本、目标版本及发布说明摘要，不执行下载替换。 |
| `--version <x.y.z>` | 最新正式版 | 指定目标版本标签（支持回滚至旧版或显式指定预发布版本，如 `v0.1.0`）。 |
| `--prerelease` | 关闭 | 将预发布版本纳入最新版检查与升级范围。 |
| `--source <url-or-dir>` | 官方 GitHub Releases | 覆写发布源为自定义镜像基址或本地目录（优先级高于 `INVER_RELEASE_BASE_URL`）。 |
| `-y` / `--yes` | 关闭 | 跳过跨主版本升级或版本回滚时的交互二次确认（非交互模式必填）。 |
| `--json` | 关闭 | 以结构化 JSON 输出检查或更新结果。 |

**安全替换与防误改约束**：
- **强制校验**：远端下载一律强制校验 `SHA256SUMS.txt`，清单缺失或哈希不匹配立即中止，不提供跳过开关。
- **新二进制自检**：替换前先以 `--version` 试跑新文件，确认可正常启动且回报版本号与目标一致。
- **Windows 进程占锁兼容**：后台常驻 `inver mcp` 进程锁住当前 `inver.exe` 时，通过同目录重命名为 `inver.exe.old.<timestamp>` 再移入新文件实现无阻塞替换，旧备份会在下次启动任意 `inver` 命令时自动静默清理；Linux/macOS 使用 `chmod +x` 与原子重命名。
- **开发态保护**：若检测到当前运行于 `dotnet` 宿主或非单文件构建目录（存在 `.deps.json` / `.runtimeconfig.json`），或目标安装目录无写权限，立即阻断覆盖并给出提示。
- **更新后规则探测**：替换完成后由新二进制只读执行 `rules status --json` 探测已挂载 Agent 规则状态；如检测到规则块版本可升级，仅明确提示运行 `inver rules inject`（或在重启新版 TUI 后按 `R` 升级）及重启 AI Agent 加载新版 MCP，绝不静默改写外部 Agent 全局配置文件。

### 3.5 `inver --help` 与 `inver --version`

```text
inver --help | -h | help
inver --version | -v | version
```

---

## 4. 工程纳管与工程上下文初始化

### 4.1 `inver scan`

远端同步模式下先自动双向同步**工程注册表**（`meta`；若无法连接基准远端则首行输出警告并降级使用本机缓存），再扫描开发根目录下的 Git 仓库并标出 `[已纳管]` 与 `[未纳管]`。

```text
inver scan [--depth <n>]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `--depth <n>` | `config.json` 的 `scanMaxDepth`（默认 `4`） | 最大目录遍历深度，须为大于等于 `1` 的整数。 |

示例：

```powershell
inver scan
inver scan --depth 3
```

### 4.2 `inver project`

管理受管工程的注册、空白骨架初始化、新机克隆与跨目录迁移（支持已 `git init` 但尚无提交的零提交新建工程）。

```text
inver project add <path>
inver project blank <path-or-id>
inver project clone <path-or-id>
inver project move <path-or-id> <target-rel-path> [--on-rollback-conflict skip|overwrite]
```

| 子命令 | 参数 | 说明 |
|---|---|---|
| `add` | `<path>` | 将开发根目录下的代码仓库（含已 `git init` 的零提交仓库）登记至 `meta` 分支的 `registry.json`（自动生成稳定短 ID `<slug>-<hash6>` 并记录 `repoUrl`）。 |
| `blank` | `<path-or-id>` | 零 Token 为受管工程创建孤儿分支 `ctx/<project-id>` 与标准空白上下文骨架（`STATE.md`、`manifest.json`、目录结构及初始代码锚点；零提交工程自动写入 `isUnborn: true` 零提交初态锚点）。 |
| `clone` | `<path-or-id>` | 在新设备上根据 `registry.json` 记录的 `repoUrl`，将缺失的代码仓库克隆到本机开发根目录对应的相对路径（目标目录已存在时安全取消）。 |
| `move` | `<path-or-id> <target-rel-path>`<br>`[--on-rollback-conflict skip\|overwrite]` | 在保持稳定 `ProjectId`、孤儿分支 `ctx/<project-id>` 与加密凭据不变的前提下，将本机受管工程目录移动至新的相对路径（支持以 `/` 结尾指定目标父目录自动保留原文件夹名），并更新 `meta` 分支的 `registry.json` 与独立迁移历史 `relocations.json`；不删除原路径遗留的空父目录。跨卷或中途终止回滚遇原位同名新文件时交互询问覆盖/跳过（非交互模式默认 `skip`，可用 `--on-rollback-conflict` 指定）。 |

示例：

```powershell
inver project add Projects/MyApp
inver project blank Projects/MyApp
inver project clone Projects/MyApp
inver project move Projects/MyApp Archive/
inver project move Projects/MyApp Archive/MyAppV2
```

### 4.3 `inver init`

先执行零 Token 本地静态体检（源码行数、文件数、语言占比、文档与测试清晰度、Git 提交活跃度），输出低/中/高三级 Token 风险卡片，再根据所选模式创建上下文或拉起无头 AI Agent 问答式初始化。若目标工程尚未纳管，会自动执行纳管登记。

```text
inver init <target> [--inspect-only] [--mode <auto|full|lightweight|light|blank>] [--agent <alias>] [-y|--yes]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `<target>` | 必填 | 受管工程相对路径、绝对路径或工程 ID。 |
| `--inspect-only` | 关闭 | 仅执行零 Token 静态体检并打印风险评估卡片，不修改上下文也不调用 AI Agent。 |
| `--mode <mode>` | `auto` | 显式指定初始化模式：<br>- `auto`：根据风险等级交互决策（高风险默认建议降级轻量初始化）<br>- `full`：全量深度初始化<br>- `lightweight`（别名 `light`）：轻量骨架 + 关键信息问答初始化<br>- `blank`：仅创建空白上下文骨架（零 Token） |
| `--agent <alias>` | `config.json` 的 `defaultAgent` | 指定托管无头问答会话使用的 AI Agent（`agy` / `claude` / `codex`）。 |
| `-y` / `--yes` | 关闭 | 非交互确认：跳过风险提示，直接按静态体检推荐模式执行。 |

> **提示**：无头多轮问答会话进行中，输入空行、`/done`、`/exit` 或 `/quit` 可结束会话；子进程会自动注入 `INVER_HEADLESS_CHILD=1`，避免递归拉起 TUI。

示例：

```powershell
# 仅零 Token 静态体检
inver init Projects/MyApp --inspect-only

# 使用 Claude Code 执行轻量初始化并跳过确认
inver init Projects/MyApp --mode lightweight --agent claude --yes
```

### 4.4 `inver import`

从任意外部历史文档目录扫描并安全导入到受管工程的工程上下文：自动按文件角色预分类至 `STATE.md`、`plans/`、`notes/`、`archive/`、`evidence/` 或本地临时区 `scratch/`，并强制跳过所有疑似包含明文凭据的文件。

```text
inver import <target> --from <dir> [--dry-run] [--fast] [--phase <phase-id>] [--agent <alias>] [-y|--yes]
```

| 选项 | 是否必填 | 默认值 | 说明 |
|---|---|---|---|
| `<target>` | 必填 | — | 目标受管工程相对路径、绝对路径或工程 ID（未纳管/未初始化时自动登记并建骨架）。 |
| `--from <dir>` | 必填 | — | 待导入的外部文档目录路径。 |
| `--dry-run` | 可选 | 关闭 | 仅打印预分类汇总与明文凭据安全拦截清单，不写入任何文件。 |
| `--fast` | 可选 | 关闭 | 仅完成本地安全落盘，不拉起后续无头 AI Agent 语义整理会话。 |
| `--phase <phase-id>` | 可选 | 无 | 为本次导入的活跃证据候选绑定所属活跃阶段 ID；未绑定阶段或超出体积上限的产物将自动降级写入本地 `scratch/`。 |
| `--agent <alias>` | 可选 | `config.json` 的 `defaultAgent` | 指定导入后语义整理阶段使用的 AI Agent（仅未启用 `--fast` 时生效）。 |
| `-y` / `--yes` | 可选 | 关闭 | 跳过导入前的交互确认提示。 |

示例：

```powershell
# 先预览分类结果与明文凭据拦截清单
inver import Projects/MyApp --from D:\OldDocs\MyApp --dry-run

# 零 Token 安全快速导入并跳过确认
inver import Projects/MyApp --from D:\OldDocs\MyApp --fast --yes
```

---

## 5. 四方同步、跨机告警与冲突处理

### 5.1 `inver status`

查询全部或单个受管工程的四方同步健康状态（联检本机代码仓、代码远端、本机上下文与基准远端）、摘要、建议操作及过期活跃证据提醒。

```text
inver status [project] [--fetch] [--json]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `[project]` | 省略表示全部活跃受管工程 | 可选，仅检测单个受管工程。 |
| `--fetch` | 关闭 | 探测前先对基准远端与代码远端执行只读 `git fetch`。 |
| `--json` | 关闭 | 以标准 JSON 数组格式输出完整状态对象，便于脚本集成。 |

常见状态徽章与健康状态标签（统一以 `[徽章] <单词> — <文本说明>` 呈现）：`[✓] Aligned` 已对齐、`[→] Relocating` 远端已迁移路径待同步搬迁本机目录、`[↓] Outdated` 待拉取、`[↑] Ahead` 待推送、`[⚡] Conflict / Diverged / Dirty / Concurrent` 存在冲突或分叉、`[!] Alert / Unanchored / Mismatched / Invalid` 同步告警拦截或仓库异常、`[○] Pending` 待初始化、`[未克隆] Missing` 本机缺少代码仓库。

### 5.2 `inver pull`

拉取基准远端工程上下文与代码远端提交，并在本机已解锁主密钥时自动将跨设备加密凭据解密到本机受限目录；若其他设备已通过 `inver project move` 调整工程路径且本机存在旧目录，显式拉取时会安全搬迁本机目录至新路径（本机未克隆的工程在批量拉取中仅保留新路径显示并静默跳过，绝不主动克隆）。若远端工程已产生首次代码提交而本机仍为干净的零提交空仓，拉取时自动安全对齐并跟踪远端分支。

```text
inver pull [project] [--skip-code] [--allow-branch-switch] [--on-rollback-conflict skip|overwrite]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `[project]` | 省略表示批量拉取 | 省略时涵盖 `enabledProjects` 白名单内的全部已初始化或待迁移未归档工程，本机未克隆工程自动跳过且不返回非零退出码。 |
| `--skip-code` | 关闭 | 仅拉取基准远端的工程上下文分支，跳过代码仓库的 `git pull --ff-only` 或零提交首次对齐。 |
| `--allow-branch-switch` | 关闭 | 与 `--skip-code` 配合使用，当本机分支与上下文锚点分支不同时允许仅拉取并合并工程上下文（绝不修改或切换代码分支）。 |
| `--on-rollback-conflict` | 交互提示（非交互默认 `skip`） | 目录迁移中止回滚遇原位同名新文件时的处理策略（`skip` / `overwrite`）。 |

### 5.3 `inver push`

依次执行前置健康校验、过期活跃证据检查与明文密钥防泄漏扫描，然后刷新代码锚点、提交并推送工程上下文至基准远端（纯本地模式下为创建本地版本提交）。当源设备补推完漏推代码并满足安全条件时，自动消除指向本机的未决同步告警。

- **零提交新建工程**：已 `git init` 但尚无提交的工程默认豁免脏工作区阻断，仅同步工程上下文（不同步未提交代码文件），并在锚点中记录 `isUnborn: true`。
- **首次提交与新分支漏推防护**：远端同步模式下，新仓做出首次提交或新分支尚未建立同名上游（含上游仍指向异名主分支如 `origin/main`）且存在未推送提交时，自动纳入未推代码护栏；授权 `--push-repo` 或 TUI 辅助推送时自动执行 `git push -u origin <branch>`，不会误推至主分支。

```text
inver push [project] [-m|--message <msg>] [--allow-dirty] [--push-repo] [--ignore-stale-evidence] [--allow-branch-switch]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `[project]` | 省略表示批量推送 | 可选目标受管工程。 |
| `-m <msg>` / `--message <msg>` | 自动生成 | 自定义工程上下文提交说明。 |
| `--allow-dirty` | 关闭 | 允许在代码仓库存在未提交改动时继续推送上下文（不将未提交改动记作有效锚点）。 |
| `--push-repo` | 关闭 | 若本地代码仓库领先代码远端或当前分支尚未建立同名上游跟踪分支，推送上下文前先代执行代码推送（`git push` / `git push -u origin <branch>`）。 |
| `--ignore-stale-evidence` | 关闭 | 忽略已完结阶段遗留的过期活跃证据提醒并继续推送。 |
| `--allow-branch-switch` | 跟随 `sync.branchSwitchPush` | 当本机分支与上下文锚点分支不一致时，确认将上下文锚点切换至当前分支并继续推送（仍校验同分支分叉、脏工作区、未推代码、远端上下文领先与防泄漏）。 |

### 5.4 `inver sync`

根据四方同步状态机自动决策执行对齐（`Aligned`）、待迁移目录搬迁（`PendingRelocation`）、拉取（`NeedPull`）、推送（`NeedPush` / `AlertIntercepted`）或双向无冲突合并后推送（`BothChanged`）；批量同步时静默跳过本机未克隆工程而不主动克隆；遇冲突或硬阻断时停止并输出下一步建议。

```text
inver sync [project] [--skip-code] [--allow-dirty] [--push-repo] [--ignore-stale-evidence] [--allow-branch-switch] [--on-rollback-conflict skip|overwrite]
```

| 选项 | 默认值 | 说明 |
|---|---|---|
| `[project]` | 省略表示批量同步 | 可选目标受管工程。 |
| `--skip-code` | 关闭 | 拉取阶段跳过代码仓库拉取。 |
| `--allow-dirty` | 关闭 | 推送阶段允许代码仓库存在未提交改动。 |
| `--push-repo` | 关闭 | 推送阶段联动推送本地代码仓库。 |
| `--ignore-stale-evidence` | 关闭 | 推送阶段忽略过期活跃证据拦截。 |
| `--allow-branch-switch` | 跟随 `sync.branchSwitchPush` | 遇到 `BranchMismatch` 时确认将上下文锚点切换至当前分支（若远端上下文领先则先仅合并上下文再推送，不触碰代码分支）。 |
| `--on-rollback-conflict` | 交互提示（非交互默认 `skip`） | 目录迁移中止回滚遇原位同名新文件时的处理策略（`skip` / `overwrite`）。 |

### 5.5 `inver alert`

查看或记录跨机同步告警（例如源设备提交代码后忘记 `git push`，在另一台设备拉取时命中 `MissingAnchor`）。

```text
inver alert list
inver alert record <project> [-m|--message <note>]
```

| 子命令与选项 | 说明 |
|---|---|
| `list` | 列出全部受管工程中未解决的跨机同步告警，区分 `[本机待处理]` 与 `[指向 <设备名>]`。 |
| `record <project>` | 向目标受管工程的 `manifest.json` 写入指向锚点源设备的未决同步告警并推送至基准远端；源设备下次探测或推送时将被优先拦截提醒。 |
| `-m <note>` / `--message <note>` | （仅 `record`）附加自定义说明文本。 |

### 5.6 `inver conflict`

查看工程上下文的三方合并冲突、按策略解决冲突，或针对上下文冲突与代码分叉启动无头 AI Agent 协助。

```text
inver conflict list <project>
inver conflict resolve <project> <file> --ours|--theirs
inver conflict assist <project> [--agent <alias>]
```

| 子命令与选项 | 说明 |
|---|---|
| `list <project>` | 列出目标受管工程当前全部未解决的上下文冲突文件，以及 `base` / `ours` / `theirs` 三方内容存在状态。 |
| `resolve <project> <file> --ours\|--theirs` | 将单个冲突文件（相对工程上下文根路径，如 `STATE.md` 或 `plans/p1.md`）按本机版本（`--ours`）或基准远端版本（`--theirs`）解决并暂存；全部文件解决后自动完成合并提交。 |
| `assist <project> [--agent <alias>]` | 针对上下文合并冲突（`ContextConflict`）或代码仓库分叉/脏冲突/分支不匹配（`RepoDiverged` / `DirtyConflict` / `BranchMismatch`），拉起无头 AI Agent 进行交互式合并或诊断协助。 |

---

## 6. 加密凭据管理（`inver secret`）

Inver 采用端到端加密（Argon2id 密钥派生 + AES-256-GCM 认证加密，绑定工程 ID 与文件路径作为 AAD）：仅将 `.invsec` 密文写入工程上下文并跨设备同步，明文仅存在于受控的本机隔离区（不进入 Git 跟踪），主密钥（VDK）托管于操作系统密钥链。

```text
inver secret status [project]
inver secret init [--passphrase <pwd>]
inver secret unlock [--passphrase <pwd> | --recovery <key>]
inver secret passwd [--new-passphrase <pwd>]
inver secret list <project>
inver secret add <project> <name> (--file <path> | --value <text>)
inver secret rm <project> <name>
inver secret materialize [project]
```

| 子命令 | 选项与参数 | 说明 |
|---|---|---|
| `status` | `[project]` | 查看基准库加密启用态、本机密钥链后端与解锁态；传入工程时同步显示该工程加密凭据总数与已解密数。 |
| `init` | `[--passphrase <pwd>]` | 首次为基准库启用 E2EE 凭据加密：生成 256-bit VDK 托管至本机密钥链，提交并推送 `vault.meta.json`，同时**仅展示一次**应急恢复密钥（请离线妥善保存）。未传 `--passphrase` 时交互式隐式输入。 |
| `unlock` | `[--passphrase <pwd>]`<br>`[--recovery <key>]` | 在新设备或未解锁本机上，使用主口令（亦可通过 `INVER_PASSPHRASE` 环境变量或交互输入提供）或应急恢复密钥解锁 VDK 并存入系统密钥链。 |
| `passwd` | `[--new-passphrase <pwd>]` | 轮换基准库主口令（需先解锁本机 VDK）。仅用新口令重新包裹 VDK 并更新 `vault.meta.json`，**无需重写任何历史 `.invsec` 密文**。 |
| `list` | `<project>` | 列出该受管工程已登记的全部加密凭据名称、密文字节大小、本机解密状态与本机隔离明文路径；**绝不输出明文内容**。 |
| `add` | `<project> <name>`<br>`--file <path>` 或 `--value <text>` | 加密并新增/覆盖单份凭据（`--file` 与 `--value` 二选一），写入 `secrets/<name>.invsec` 并同步解密到本机；使用 `--file` 时**整个文件的全部内容都会被完整加密作为一份凭据**（只读复制，不删原文件）。 |
| `rm` | `<project> <name>` | 移除指定凭据的云端 `.invsec` 密文与本机解密文件。 |
| `materialize` | `[project]` | 使用本机已解锁主密钥，将指定工程或全部已初始化工程的 `.invsec` 密文重新解密到本机 `secrets-plain/` 目录。 |

### 6.1 防泄漏豁免与本地跳过机密（`inver leak`）

```text
inver leak list <project>
inver leak allow <project> <rel-path> [--whole-file] [--allow-known-secret] [--reason <text>]
inver leak skip-local <project> <path> [--reason <text>]
inver leak revoke <project> <id-or-path> [--local]
```

| 子命令 | 说明 |
|---|---|
| `list <project>` | 列出该工程跨设备同步的**泄漏豁免（Leak Exemption）**与纯本机存放的**本地跳过机密（Local-Only Skip）**。 |
| `allow <project> <rel-path>` | 扫描目标文档并将当前未豁免命中记录为指纹级（路径 + 规则 + SHA-256 哈希）或 `--whole-file` 泄漏豁免写入 `manifest.json`；命中本工程真实已知加密凭据时必须显式附加 `--allow-known-secret`。 |
| `skip-local <project> <path>` | 标记仅限本机存放、绝不上云的机密文件：传入外部绝对路径时登记为导入源地跳过；传入上下文相对路径时自动移入受 `.gitignore` 排除且收紧权限的 `secrets-local/` 并移出 Git 索引。 |
| `revoke <project> <id-or-path>` | 撤销指定的泄漏豁免或本地跳过记录（撤销本地跳过不会删除磁盘文件）。 |

### 6.2 独立本机配置管理（`inver config`）

```text
inver config list
inver config get <key>
inver config set <key> <value>
inver config reset <key>
```

与 TUI 底部 `Co̲nfig` 配置中心共用全部键名与校验规则，覆盖：
- **同步与权限授权**：`sync.assistedRepoPush`（`ask`/`auto`/`off`）、`sync.dirtyWorktreePush`（`ask`/`off`）、`sync.staleEvidence`（`ask`/`ignore`/`off`）、`sync.branchSwitchPush`（`ask`/`auto`/`off`）、`sync.autoPullCode`（`true`/`false`）、`sync.autoSyncMetaOnStartup`（`true`/`false`）
- **运行与界面偏好**：`agent.default`、`tui.theme`（`dark`/`default`）、`tui.driver`（`auto`/`windows`/`ansi`）、`tui.autoLaunch`、`language`、`scan.maxDepth`
- **护栏与体检阈值**：`limits.maxEvidenceFileBytes`、`limits.maxEvidenceTotalBytes`、`limits.maxStateLines`、`limits.lowRiskMaxLoc`、`limits.lowRiskMaxFiles`、`limits.highRiskMinLoc`、`limits.highRiskMinFiles`

示例：

```powershell
# 1. 首次启用基准库 E2EE 加密（建议交互输入口令，避免命令历史留痕）
inver secret init

# 2. 添加项目 .env 文件为加密凭据并推送密文
inver secret add Projects/MyApp env-local --file D:\DEV\Projects\MyApp\.env.local
inver push Projects/MyApp

# 3. 另一台设备解锁并拉取后自动解密到本机受限目录
inver secret unlock
inver pull Projects/MyApp
inver secret list Projects/MyApp
```

---

## 7. AI Agent 规则挂载与内置 MCP Server

### 7.1 `inver rules`

对本机主流 AI Agent 的全局规则 Markdown 文件与 MCP 配置文件执行可逆、幂等的挂载、跨语言原地切换与无痕卸载。任何文件修改前均自动生成同目录 `.inver.bak` 备份，且绝不触碰标记块之外的用户规则或其他 MCP 服务配置。

内置托管目标：

| Agent 名称 | `--agent` 别名 | 全局规则文件 | MCP 配置文件与格式 |
|---|---|---|---|
| `antigravity` | `agy` / `antigravity` / `gemini` | `~/.gemini/GEMINI.md` | `~/.gemini/config/mcp_config.json`（JSON） |
| `claude` | `claude` / `claudecode` / `claude-code` | `~/.claude/CLAUDE.md` | `~/.claude.json`（JSON） |
| `codex` | `codex` | `~/.codex/AGENTS.md` | `~/.codex/config.toml`（TOML） |

命令语法：

```text
inver rules status [--agent <all|agy|claude|codex>] [--lang <code>] [--json]
inver rules inject [--agent <all|agy|claude|codex>] [--lang <code>] [--command <path>]
inver rules eject [--agent <all|agy|claude|codex>]
```

| 子命令 | 可选参数 | 说明 |
|---|---|---|
| `status` | `--agent <alias\|all>`<br>`--lang <code>`<br>`--json` | 检查全部或指定 Agent 的规则块是否已安装、版本号、已安装语言标签、是否最新，以及 MCP 注册状态与 `command` 可执行路径是否有效。传入 `--lang` 时按该期望语言判断是否需要跨语言更新；传入 `--json` 时输出结构化 JSON 数组（含 `mcpCommand` 与 `mcpCommandValid`）。 |
| `inject` | `--agent <alias\|all>`<br>`--lang <code>`<br>`--command <path>` | 幂等注入、升级或**原地跨语言切换** `<!-- inver:rules:start ... -->` 规则块，并注册 `inver` stdio MCP 服务。省略 `--lang` 时跟随当前语言；`--command` 可显式覆盖写入 MCP 配置的 `inver` 可执行路径（默认自动解析当前 `inver` 路径）。 |
| `eject` | `--agent <alias\|all>` | 无痕移除 Inver 规则标记块（连同多余空行）与 `inver` MCP 条目，保留所有用户原有内容。 |

示例：

```powershell
# 查看全部 Agent 规则挂载与 MCP 状态
inver rules status

# 挂载中文规则块到全部内置 Agent
inver rules inject --agent all --lang zh-CN

# 将 Antigravity 的 GEMINI.md 中 Inver 规则块原地切换为英文
inver rules inject --agent agy --lang en-US

# 无痕卸载 Codex 的 Inver 挂载
inver rules eject --agent codex
```

### 7.2 `inver mcp`

启动内置 stdio MCP Server（JSON-RPC over stdin/stdout），通常由 `inver rules inject` 注册后由 AI Agent 客户端自动拉起，无需手动常驻运行。启动后会按 `config.json` 的 `autoLaunchTui` 策略异步执行单实例 TUI 聚焦或拉起（不阻塞 stdio 通道）。

```text
inver [--lang <code>] mcp
```

**内置 13 项 MCP 工具速查**：

| 工具名 | 职责说明 |
|---|---|
| `inver_bootstrap` | 低 Token 启动复原：一次返回锚点对齐状态、未决同步告警、`STATE.md`、活跃阶段、活跃文件索引与凭据名列表 |
| `inver_list` | 按类别（`plans` / `notes` / `archive` / `evidence`）列出工程上下文文件索引 |
| `inver_read` | 按相对路径读取指定文档（支持 1-based 行范围分片；禁止读取 `secrets*`） |
| `inver_write` | 创建或更新 `STATE.md`、`plans/*` 或 `notes/*`（强制执行明文防泄漏拦截与行数告警） |
| `inver_search` | 在持久上下文内按关键词全文检索（自动排除凭据与临时区） |
| `inver_archive` | 将已完结的 `plans/*` 或 `notes/*` 移入 `archive/` |
| `inver_phase_update` | 新增或激活开发阶段（写入 `manifest.json`） |
| `inver_phase_close` | 关闭指定开发阶段（若仍存在绑定该阶段的未处置活跃证据则拒绝关闭） |
| `inver_evidence_register` | 登记轻量跨机活跃证据至 `evidence/`（强制绑定活跃阶段并校验体积与防泄漏） |
| `inver_evidence_demote` | 将活跃证据降级移入本机临时区 `scratch/`（退出跨设备同步，本机保留） |
| `inver_evidence_clean` | 删除过期活跃证据文件并移除台账项 |
| `inver_secret_list` | 仅列出加密凭据元信息与本机明文隔离路径，绝不返回明文内容 |
| `inver_sync_status` | 只读查询当前工程四方同步健康状态、代码锚点、过期证据数与未决同步告警 |

---

## 8. 交互式 TUI 快捷键速查

运行 `inver` 或 `inver tui` 进入全屏深色交互控制台后，底部快捷栏以词内单字母下划线标注快捷键（`F5` 功能键保留键名）：

| 底部显示 | 按键 | 功能 |
|---|---|---|
| `Sc̲an` | `A` | 先同步工程注册表再扫描开发根目录，并在选择弹窗（默认全不选，不写入主列表）中勾选纳管目标仓库 |
| `S̲ync` | `S` | 对当前工程执行智能同步（遇阻断弹出交互授权、泄漏明细或克隆/告警引导） |
| `P̲ull` | `P` | 对当前工程执行拉取（`pull`） |
| `Pu̲sh` | `U` | 对当前工程执行推送（支持代码仓辅助推送确认、过期证据一键降级与泄漏豁免/本地跳过） |
| `Al̲l` | `L` | 先同步工程注册表再打开一键批量操作弹窗，对全部已初始化受管工程统一执行 `Sync All` / `Pull All` / `Push All`（弹窗内可直按 `S` / `P` / `U`） |
| `I̲nit` | `I` | 展示完整零 Token 静态体检（含语言占比与 Git 历史），支持临时选 Agent 启动无头初始化 |
| `B̲lank` | `B` | 为当前工程创建零 Token 空白上下文骨架（`project blank`） |
| `Im̲port` | `M` | 从外部目录预分类并导入（展示总大小、活跃阶段绑定与疑似凭据三态处置） |
| `C̲onflict` | `C` | 查看上下文冲突文件，支持逐文件选保留本机/采用远端或启动无头 Agent 协助/诊断 |
| `Se̲cret` | `E`（兼容 `K`） | 打开完整加密凭据管理窗（初始化/解锁/新建多行/添加现有文件/删除/解密到本地/修改主口令）及泄漏豁免与本地跳过管理页 |
| `R̲ules` | `R` | 按单个 Agent 勾选挂载/升级或无痕卸载规则与 MCP，支持切换目标规则语言；若检测到已挂载规则块过时或 MCP 命令路径失效，弹窗顶部显式提醒并默认预勾选待修复项 |
| `Co̲nfig` | `O` | 打开独立配置中心（同步授权策略、运行与主题语言偏好、自动更新策略、7 项护栏阈值，保存即生效；顶部直达「版本与更新」） |
| 窗口快捷键 / Config 入口 | `V` | 打开独立「版本检查与原地更新」弹窗：手动检查最新版本、查看 Release 说明摘要与一键校验替换；有新版本或过时规则时在窗口标题栏（`[↑vX.Y.Z]` / `[R↑]`）及无同步告警的顶部横幅提示 |
| 详情栏按钮 | `F` | 在系统文件管理器中打开当前工程上下文存放目录（Windows `explorer.exe` / macOS `open` / Linux `xdg-open`） |
| 详情栏按钮 | `T` | 打开「移动受管工程」弹窗，将当前本机存在的受管工程迁移至新的相对路径（支持末尾 `/` 指定目标父目录并实时预览最终路径），同时跨设备同步迁移历史 |
| `F5 Refresh` | `F5` | 主动双向同步基准远端工程注册表并联网刷新全部受管工程状态（基准远端不可达时记日志并继续刷新本机状态） |
| `Q̲uit` | `Q` | 退出 TUI 主控制台 |

> **无头 Agent 会话窗快捷键**：输出区自动换行、禁用横向滚动并采用 CJK 友好 Markdown 渲染与动态工作态图标；多行输入区按 `Enter` 发送，按 `Shift+Enter` / `Ctrl+Enter` / `Ctrl+J` 换行，输入 `/done`、`/exit`、`/quit` 或按 `Esc` 结束关闭。

---

## 9. 配置文件、默认路径与环境变量

### 9.1 默认数据与配置路径

| 平台 | 本机配置文件 `config.json` | 默认基准库目录 `VaultPath` |
|---|---|---|
| Windows | `%APPDATA%\inver\config.json` | `%APPDATA%\inver\vault` |
| Linux / macOS | `$XDG_CONFIG_HOME/inver/config.json`（未设时为 `~/.config/inver/config.json`） | `$XDG_CONFIG_HOME/inver/vault`（未设时为 `~/.config/inver/vault`） |

### 9.2 `config.json` 核心字段说明

| 字段 | 类型 / 取值 | 说明 |
|---|---|---|
| `language` | `"auto"` / `"zh-CN"` / `"en-US"` 等 | 默认显示与规则语言。 |
| `deviceId` | 字符串 | 本机稳定唯一标识（首次 `setup` 生成，重复 `setup` 保持不变）。 |
| `deviceName` | 字符串 | 本机展示名。 |
| `devRoot` | 绝对路径 | 本机开发根目录。 |
| `vaultPath` | 绝对路径 | 本机基准库根目录。 |
| `vaultRemote` | 字符串或省略 | 基准远端 Git 地址（纯本地模式下省略）。 |
| `mode` | `"synced"` / `"local"` | 远端同步模式或纯本地保密模式。 |
| `defaultAgent` | `"antigravity"` / `"claudeCode"` / `"codex"` | 无头编排（`init` / `import` / `conflict assist`）默认调用的 AI Agent。 |
| `autoLaunchTui` | `"always"` / `"onAttention"` / `"off"` | Agent 拉起 `inver mcp` 时自动弹出/聚焦 TUI 的策略。 |
| `scanMaxDepth` | 整数（默认 `4`） | `inver scan` 默认最大扫描深度。 |
| `enabledProjects` | 字符串数组（默认 `[]`） | 本机批量 `pull` / `push` / `sync` 的受管工程 ID 白名单；为空表示涵盖全部未归档已初始化工程。 |
| `limits` | 对象 | 体积护栏与静态体检阈值（`maxEvidenceFileBytes` 默认 5 MiB、`maxEvidenceTotalBytes` 默认 30 MiB、`maxStateLines` 默认 150、`lowRiskMaxLoc` 默认 20000、`lowRiskMaxFiles` 默认 200、`highRiskMinLoc` 默认 80000、`highRiskMinFiles` 默认 600）。 |
| `update.autoCheck` | `"auto"` / `"on"` / `"off"` | 启动 TUI 时的后台 24 小时冷却版本检查策略（默认 `auto`：远端同步模式开启、纯本地保密模式关闭不外联；检查缓存独立存于同级 `update-state.json`）。 |

### 9.3 环境变量一览

| 环境变量 | 说明 |
|---|---|
| `INVER_LANG` | 覆盖默认语言（如 `zh-CN`、`en-US`），优先级低于命令行前置 `--lang`、高于 `config.json`。 |
| `INVER_CONFIG_PATH` | 指定自定义 `config.json` 绝对路径（适用于隔离测试或多套配置切换）。 |
| `INVER_RELEASE_BASE_URL` | 覆写版本检查、原地自更新与安装脚本的发布源基址（支持自定义镜像 URL 或本地目录源）。 |
| `GITHUB_TOKEN` | 可选透传给 GitHub Releases API 以提升匿名限流配额。 |
| `INVER_PASSPHRASE` | 在无头服务器或非交互脚本中为 `inver secret unlock` 及凭据自动解密提供基准库主口令。 |
| `INVER_HEADLESS_CHILD` | 内部护栏变量：由 Inver 启动无头 Agent 子进程时自动设为 `1`，用于抑制子进程拉起 MCP 时递归弹出 TUI 窗口。 |
| `XDG_CONFIG_HOME` | （Linux / macOS）自定义配置与基准库默认父目录。 |

---

## 10. 典型工作流速查

### 10.1 第二台设备接入已有基准远端

```powershell
# 1. 初始化本机（指向同一基准远端，开发根目录路径可与第一台不同）
inver setup --dev-root C:\Work --device-name Laptop-Win --remote git@github.com:user/inver-vault.git --lang zh-CN

# 2. 若基准库已启用加密凭据，解锁本机系统密钥链
inver secret unlock

# 3. 挂载本机 AI Agent 规则块与 MCP 服务
inver rules inject --agent all

# 4. 查看受管工程列表，按需一键克隆缺失的代码仓并拉取上下文
inver status --fetch
inver project clone Projects/MyApp
inver pull Projects/MyApp
```

### 10.2 跨机漏推代码后的告警与自动消警

```powershell
# 在设备 B 拉取时发现 MissingAnchor（源设备 A 忘记 git push 代码）：
inver alert record Projects/MyApp -m "origin 缺少最新提交，请回设备 A 补推"

# 回到设备 A 后查看待处理告警并补推代码 + 推送上下文（自动消警）：
inver alert list
inver push Projects/MyApp --push-repo
```
