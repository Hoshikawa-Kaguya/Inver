# Inver 设计蓝图

> **Inver** 是一款跨平台（Windows / Linux / macOS）的 CLI + TUI + stdio MCP 一体化工具，用于在多台开发机与多种 AI Agent（Antigravity、Claude Code、Codex）之间稳固、标准化、版本化地同步**工程上下文**，并将其与代码仓库版本严格锚定。

相关核心词汇以 [GLOSSARY.md](../GLOSSARY.md) 为准，关键架构权衡记录见 `docs/adr/`：
- [单基准库每工程独立孤儿分支与本地 Worktree 托管](./adr/0001-single-vault-orphan-branches.md)
- [内置 stdio MCP 作为 AI Agent 的主交互接口](./adr/0002-mcp-primary-agent-interface.md)
- [同仓客户端信封加密凭据与系统密钥链托管](./adr/0003-client-side-e2ee-secrets.md)
- [Zero-LLM 核心与托管本机无头 Agent 初始化编排](./adr/0004-headless-agent-orchestration.md)
- [敏感拦截三态模型与人工独占治理边界](./adr/0005-leak-exemption-and-local-skip.md)
- [裸单文件发布契约、安全原地自更新与纯本地零外联边界](./adr/0006-self-update-and-release-distribution.md)
- [工程迁移时的稳定身份不变性、独立迁移历史与延迟本机目录同步](./adr/0007-project-relocation-and-stable-identity.md)

---

## 1. 用户完整工作流（End-to-End Journeys）

### 1.1 全生命周期总览

```mermaid
flowchart TD
    S0["1. 一键脚本安装 Inver"] --> S1["2. inver setup: 配置 Dev Root / 基准远端或纯本地 / 主口令"]
    S1 --> S2["3. inver rules inject: 挂载 Antigravity / Claude Code / Codex 规则与 MCP"]
    S2 --> S3{"工程是否已有上下文?"}
    S3 -->|新建| S4["inver init: 本地静态体检 -> 风险预警 -> 托管无头 Agent 问答初始化"]
    S3 -->|已有文档目录| S5["inver import: 预分类确认 -> 原样迁入或无头 Agent 规范化重构"]
    S3 -->|另一台设备已建好| S6["inver pull: 同步注册表与工程上下文"]
    S4 --> S7["4. 日常开发: 任意 Agent 通过 MCP 低 Token 复原与更新上下文"]
    S5 --> S7
    S6 --> S7
    S7 --> S8["5. 离开本机前: 代码 commit+push -> inver push 校验并推送上下文"]
    S8 --> S9["6. 切到另一台设备: inver pull 校验锚点 -> 代码 ff-only 对齐 -> 上下文合并与凭据静默解密"]
    S9 -->|正常对齐| S7
    S9 -->|源机漏 push 或离线| S10["写入跨机同步告警 Sync Alert -> 回到源机第一时间拦截消警"]
    S9 -->|代码分叉或上下文冲突| S11["TUI 选择人工处理或交由 Agent 协助诊断/语义合并"]
    S10 --> S7
    S11 --> S7
```

---

### 1.2 场景 A：首台设备一键安装与初始搭建（设备 A）

1. **一键安装**：执行对应平台安装脚本（见第 9.3 节），脚本自动放置单文件可执行程序并写入用户 `PATH`，装完立刻可用。
2. **环境体检**：运行 `inver doctor`，检查 `git` 版本、系统密钥链状态、本机已安装的 Agent CLI（`agy`、`claude`、`codex`）及当前规则挂载状态。
3. **初始化本机与基准库**：运行 `inver setup`（或在无配置启动 `inver` TUI 时自动进入引导向导）：
   - 设置本机**开发根目录（Dev Root）**（如 `D:\DEV` 或 `~/dev`）与设备名称（如 `Desktop-Win`）；
   - 配置**基准远端（Vault Remote）**（任意标准 Git URL，如自建 Gitea/GitLab/SSH/GitHub 私有库；或选择**纯本地模式**留空）；
   - 设定**加密凭据**主口令（纯本地模式可选跳过），Inver 生成库数据密钥（VDK）并将密钥托管至操作系统密钥链，同时提示保存一次性应急恢复密钥（Recovery Key）；
   - 选择默认的无头初始化 Agent（`agy` / `claude` / `codex`）。
4. **一键挂载 Agent 规则与 MCP**：运行 `inver rules inject`（或在 TUI 的 Rules 面板勾选目标 Agent），自动向对应全局规则文件写入带版本标记块的极简规则，并在对应配置中注册 `inver` stdio MCP Server。
5. **批量发现与纳管根目录下的已有工程（零 Token）**：
   - 完成配置后，向导自动执行 `inver scan`（后续也可随时在 TUI 按 `Sc̲an` 触发），在远端同步模式下先自动同步**工程注册表**，再递归扫描**开发根目录**下的已有 Git 仓库（跳过构建与依赖目录，默认扫描深度 4 层）；
   - 扫描发现的未纳管仓库仅在选择对话框中展示（默认全不选，0 项勾选时禁用确认按钮），选定并确认后写入 `meta/registry.json` 并推送至**基准远端**，初始标记为 `[○ 待初始化]`（不强迫一次性跑完初始化）；
   - 随后在主界面中按需对单个待初始化工程任选三种落地方式：**`[I]nit`**（静态体检 + 无头问答初始化）、**`[M]Import`**（导入已有外部文档目录）、**`[B]lank`**（零 Token 直接生成空白标准骨架与首个代码锚点）。

---

### 1.3 场景 B：新设备快速接入（设备 B）

1. 在设备 B 运行一键安装脚本。
2. 运行 `inver setup`：输入设备 B 自己的**开发根目录**（盘符/操作系统可与设备 A 不同）、设备名（如 `Laptop-Linux`）与**同一个基准远端地址**。
3. Inver 自动克隆**基准库**的 `meta` 分支，带出所有已纳管的**受管工程**相对路径清单，无需重新录入；同时自动对照设备 B 的**开发根目录**核对本地目录，对尚未克隆的工程标示 `[未克隆]`，并支持按注册表记录的 `repoUrl` 一键按正确相对路径 `git clone`。
4. 输入一次主口令（或提供应急恢复密钥）完成解锁，VDK 自动存入设备 B 密钥链（无头 Linux 环境按降级策略处理）。
5. 运行 `inver rules inject` 挂载设备 B 上的 Agent，随后打开 `inver` TUI，即可看到所有工程的状态并一键拉取所需工程。

---

### 1.4 场景 C：为尚无上下文的工程执行初始化（`inver init`）

```mermaid
sequenceDiagram
    actor U as 开发者
    participant I as Inver TUI/CLI
    participant A as 无头 Agent (agy/claude/codex)
    participant M as Inver MCP Server

    U->>I: 选择未纳管工程并触发 Init
    I->>I: 零 Token 静态体检 (体量 + 代码结构健康度)
    alt 红色高风险 (体量大且清晰度低)
        I-->>U: 弹出 Token 消耗风险警告 (全量 / 轻量降档 / 取消)
        U->>I: 确认模式并选定本机 Agent
    else 绿/黄风险
        I-->>U: 展示体检摘要并确认 Agent
        U->>I: 确认启动
    end
    I->>A: 以无头 JSON 流模式启动 (代码仓只读 + 绑定 Inver MCP)
    loop 多轮问答直至完成
        A-->>I: 流式输出探索进度与澄清问题
        I-->>U: 在 TUI 对话视图实时展示问题
        U->>I: 输入回答
        I->>A: 续接会话发送用户回答
        A->>M: 通过 MCP 写入 STATE.md / plans / notes
    end
    A-->>I: 声明初始化完成并退出
    I->>I: 验收必备文件完整性、写入首个代码锚点、提交孤儿分支
    I-->>U: 展示初始化结果与摘要
```

1. **零 Token 静态体检**：扫描源码文件数、有效代码行数（LOC）、目录复杂度、文档与测试覆盖信号、超大单文件占比及近期 Git 提交活跃度。
2. **风险分级拦截**：体量大且清晰度低时触发高 Token 消耗警告，可选择**降档为轻量初始化**（仅读入口文件 + 最近 N 条提交 + 问答），避免失控消耗额度。
3. **受控无头多轮问答**：Inver 以子进程托管所选 Agent，权限严格收敛为“目标代码仓库只读 + 通过内置 MCP 写入新工程上下文”，TUI 实时展示进度与问题并接管多轮输入，支持中途暂停或取消。
4. **验收与建分支**：验证 `STATE.md` 等必备内容落盘且无密钥泄漏后，记录当前工程分支与 `HEAD` 作为首个**代码锚点**，提交至新孤儿分支 `ctx/<project-id>` 并注册到 `meta`。

---

### 1.5 场景 D：导入已有外部文档目录（`inver import`）

面向任意已有本地笔记/规划文档目录（不绑定任何特定目录名）：
1. 指定目标**受管工程**与待导入的外部目录路径。
2. **确定性预分类扫描**：自动将目录内文件分为四组候选——疑似凭据文件（建议转为**加密凭据**）、大体积/二进制文件（建议归入**本地临时区**，允许勾选仍需跨机保留的验证文件为**活跃证据**）、Markdown/文本文档（归入**持久上下文**）、忽略项。
3. 用户在 TUI 核对并微调分流清单，选择整理模式：
   - **零 Token 快速导入**：按语义无痕迁入标准上下文目录（根 `STATE.md`、`plans/`、`notes/`、`archive/`、`evidence/` 与本地 `scratch/`，不创建二级 `imported/` 目录），并在缺少根 `STATE.md` 时自动补录入口文档链接；
   - **无头 Agent 规范化重构**：托管无头 Agent 读取旧文档，按标准结构重整为 `STATE.md`、`plans/`、`notes/` 与 `archive/`。
4. 导入过程默认**只读复制**，不自动删除源目录，由用户确认无误后自行清理原目录。

---

### 1.6 场景 E：日常开发与多会话/多 Agent 低 Token 复原

1. 开发者直接在受管工程目录中打开任意已挂载的 Agent（如今天用 Antigravity，明天换 Claude Code 或 Codex），**无需先手动启动 Inver**：
   - Agent 启动后自动拉起 `inver mcp` 子进程；若此时本机尚未运行 Inver TUI，`inver mcp` 在桌面环境下异步于独立终端窗口自动拉起 TUI 并聚焦到当前工程（若 TUI 已开着，则不重复拉起，仅静默切换焦点并刷新状态）；
   - **TUI 与 `inver mcp` 是完全独立的两个进程**：开发途中随时关闭 Inver TUI 窗口完全不影响后台的 `inver mcp` 进程，Agent 的全部上下文读写与治理能力持续可用。
2. 全局极简规则提示 Agent：遇到工程进度、计划、设计笔记、阶段验证或凭据索引时，直接调用 `inver` MCP 工具。
3. **开场极低 Token 复原**：Agent 调用 `inver_bootstrap`（传入当前工作目录），一次性获取**代码锚点**校验状态、压缩后的 `STATE.md`、当前活跃阶段及文件标题索引，再按需定向调用 `inver_read` 读取特定计划或笔记，不盲目全量扫描目录。
4. **开发与活跃证据治理**：
   - 验证阶段产生的轻量验证脚本/关键日志/必要截图通过 MCP 登记入 `evidence/`，并强制关联当前阶段 ID；
   - 阶段结束调用 `inver_phase_close` 时，MCP 自动列出该阶段遗留的 `evidence/` 文件，要求 Agent 显式执行降级移入本机 `scratch/` 或删除（或续绑下一阶段），防止验证垃圾滞留。
   - 若本机存在未消警的**同步告警（Sync Alert）**，`inver_bootstrap` 返回结果会在最顶部显式标出，提醒优先处理代码同步。

---

### 1.7 场景 F：跨设备切换标准闭环（设备 A → 设备 B）

1. **离开设备 A（推送）**：
   - 开发者先正常完成代码仓库的 `git commit` 与 `git push`；
   - 运行 `inver`（在 TUI 中按 Push / Sync）或执行 `inver push`；
   - Inver 依次校验：代码工作区干净、本地分支已推送到 `origin`、无过期未处置的 `evidence/`、无明文密钥混入普通文档；
   - 校验通过后：自动加密变更的凭据文件、刷新 `manifest.json` 的**代码锚点**、提交并推送该工程的独立孤儿分支 `ctx/<project-id>`。
   - **纯调研/文档场景**：若代码仓库一行未改（HEAD 与上次锚点相同）但上下文有新修改，推送照常放行。
2. **切到设备 B（拉取）**：
   - 运行 `inver`（TUI 按 Pull / Sync）或 `inver pull`；
   - Inver 拉取**基准远端**的 `meta` 与目标工程孤儿分支，同时对代码仓库执行只读 `git fetch`；
   - 四方核对通过（锚点存在于 `origin`、本机工作区干净、双端分支一致、本机代码可安全快进）→ 自动执行 `git pull --ff-only` 对齐代码 → 合并上下文分支 → 静默解密本机凭据到 `secrets-plain/`；
   - 直接启动任意 Agent 即可无缝衔接。

---

### 1.8 场景 G：异常、源机漏 Push 与冲突处理闭环

#### 子场景 G1：源机 A 忘 Push 且已离线（Sync Alert 跨机记账）
1. 设备 B 拉取时，Inver 发现上下文中的**代码锚点**提交 `abc1234` 在代码远端 `origin` 中不存在。
2. Inver 立即阻断常规同步，标红提示：`上下文基于提交 abc1234（来源：Desktop-Win），但代码远端未找到该提交，疑似来源设备尚未执行 git push`。
3. TUI 提供两种处理选择：
   - **记账并暂停**：写入一条指向 `Desktop-Win` 的**同步告警（Sync Alert）**到 `manifest.json` 并推送到**基准远端**，暂停在设备 B 上修改该工程；
   - **记账并只读/规划继续**：同样写回并推送该 `Sync Alert`，允许在设备 B 上浏览历史上下文或补充与新代码无关的规划笔记，界面与 MCP `inver_bootstrap` 持续挂红色“代码未对齐”警示。
4. 回到 `Desktop-Win` 后，一启动 `inver` 拉取到该 `Sync Alert`，界面顶部立即标红置顶拦截，指出缺失提交并引导先完成 `git push`（或处理与设备 B 的分叉）；待代码与锚点重新对齐后自动消警。

#### 子场景 G2：双端代码分叉或强推
- Inver 检测到本机与 `origin` 各自存在新提交（分叉）或发生 non-fast-forward 强推时，阻断同步并列出双端提交摘要与分支差异。
- 用户可在 TUI 选择：**自行手动处理**，或**启动 Agent 只读诊断**——托管无头 Agent 仅只读分析双端 commit log 与 diff，输出冲突风险点与建议的 Git 操作步骤；Inver 绝不替用户自动执行破坏性 Git 写操作。

#### 子场景 G3：上下文文档三方冲突
- 两台设备离线修改了同一篇 Markdown 上下文时，Inver 先尝试 Git 自动无损合并。
- 发生行级冲突时进入冲突处理视图，提供四个选项：**保留本机** / **采用远端** / **调用外部编辑器手动解决** / **交由 Agent 协助语义合并**（无头 Agent 读取共同祖先 base、ours、theirs 生成语义合并结果与 diff 预览，**经用户在 TUI 明确确认后再写回并提交**）。

---

### 1.9 场景 H：纯本地保密模式

- 适用于内网隔离或禁止将上下文推送至外部 Git 服务器的环境。
- 在 `inver setup` 中将**基准远端**留空即可启用：
  - 所有**工程上下文**仍按独立孤儿分支存放在本机**基准库**中，享有完整的本地版本历史与回滚能力；
  - `inver mcp`、`inver init`、静态体检、`inver rules`、阶段证据治理与代码锚点校验照常工作；
  - 同步操作变为“本地快照校验与提交（Snapshot / Checkpoint）”，不发起任何网络通信。

---

## 2. 存储架构与配置模型

### 2.1 基准库 Git 拓扑与本地布局

```text
<VaultPath>/                              # 默认位于用户数据目录，可自定义
├── repo.git/                             # 裸仓 (bare repository)，关联可选 Vault Remote
├── locks/                                # 本机跨进程工程级写锁，保障 TUI 与 MCP 并发安全
└── worktrees/
    ├── _meta/                            # worktree -> 默认主分支 meta
    │   ├── README.md                     # 基准库说明首页
    │   ├── registry.json                 # 跨设备共享的受管工程注册表（稳定 ID + 当前相对路径与修订号）
    │   ├── relocations.json              # 独立的跨设备工程迁移历史轨迹（支持多跳追踪与 LWW 并集合并）
    │   └── vault.meta.json               # 基准库格式版本与 VDK 加密头
    └── projects/
        └── <project-id>/                 # worktree -> 孤儿分支 ctx/<project-id>
            └── ...                       # 该工程的规范化工程上下文（见第 3 节）
```

- **分支隔离**：每新增一个**受管工程**，Inver 为其分配稳定短 ID（如基于相对路径规范化生成的 `slug-hash6`）并创建独立孤儿分支 `ctx/<project-id>`，提交历史彼此完全独立。
- **默认主分支（`meta`）**：基准库不创建 `main` 或 `master` 分支，本地裸仓直接以 `meta` 为默认 `HEAD` 分支并在其中维护 `README.md`、`registry.json` 与 `vault.meta.json`。首次推送 `meta` 时，自动识别首个推送分支的平台（如 GitHub）会自动将 `meta` 设为默认分支；若自托管平台（如部分 Gitea/GitLab 配置）仍将空仓 `HEAD` 留在未创建的分支上，`inver setup` 会通过 `ls-remote --symref` 检测并明确提示在平台设置中将默认分支切换为 `meta`。
- **跨平台路径标准化**：`registry.json` 中的工程相对路径一律以 POSIX 正斜杠 `/` 存储（例如 `Projects/Tool/ProcMaid`），运行时与本机 `devRoot` 动态拼接并转换为当前操作系统路径分隔符。

### 2.2 配置分层（跨设备共享 vs 本机独有）

| 配置文件 | 存储位置 | 同步范围 | 核心字段 |
|---|---|---|---|
| `registry.json` | 基准库 `meta` 分支 | 跨设备同步 | `schemaVersion`、`projects[]`（`id`、`relPath`、`displayName`、`repoUrl`、`branch`、`initialized`、`createdAt`、`archived`、`relPathRevision`、`relPathUpdatedAtUtc`） |
| `relocations.json` | 基准库 `meta` 分支 | 跨设备同步 | `schemaVersion`、`entries[]`（`projectId`、`fromRelPath`、`toRelPath`、`revision`、`movedAtUtc`、`deviceId`、`deviceName`），独立记录跨设备工程迁移轨迹 |
| `vault.meta.json` | 基准库 `meta` 分支 | 跨设备同步 | `schemaVersion`、`vaultId`、`encryptionEnabled`、`kdfParams`（Argon2id 参数与盐）、`wrappedVdk`、`recoveryWrappedVdk` |
| `config.json` | Windows `%APPDATA%\inver\config.json`<br>Linux/macOS `~/.config/inver/config.json` | 仅本机 | `deviceId`、`deviceName`、`language`、`devRoot`、`vaultPath`、`vaultRemote`、`mode`、`defaultAgent`、`autoLaunchTui`、`scanMaxDepth`、`enabledProjects`、`limits`、`sync`（**代码仓辅助推送** / 脏工作区 / 过期证据 / 分支切换更新锚点 / 拉取快进代码 / 启动同步注册表策略）、`tui`（深色主题与终端驱动偏好）、`update`（TUI 后台自动版本检查策略 `auto`/`on`/`off`） |
| `update-state.json` | 与 `config.json` 同级目录 | 仅本机 | 最近一次版本检查时间戳、探测到的最新版本标签与发布摘要（24 小时冷却缓存，不污染 `config.json` 且不入基准库） |
| `local-skips.json` | `<VaultPath>/local-skips.json` | 仅本机 | 各工程已登记的**本地跳过机密（Local-Only Skip）**台账，绝不上云 |

---

## 3. 工程上下文契约与四层内容治理

### 3.1 标准目录结构

每个**受管工程**对应的 `worktrees/projects/<project-id>/` 采用统一契约：

```text
<project-context-worktree>/
├── manifest.json          # 工具托管元数据：代码锚点、阶段定义、活跃证据台账、Sync Alert
├── STATE.md               # 必选低 Token 入口（推荐 <= 150 行）：目标、当前阶段、下一步、阻塞项
├── plans/                 # 实施计划与任务拆解（Markdown）
├── notes/                 # 调研笔记、设计草稿、踩坑记录（Markdown）
├── archive/               # 已完结阶段的计划与笔记归档
├── evidence/              # 活跃证据：绑定当前阶段的轻量验证脚本/关键日志/必要截图
├── secrets/               # 加密凭据密文（*.invsec），逐文件加密入库
├── .gitignore             # 固定忽略 scratch/、secrets-plain/ 与 secrets-local/
├── scratch/               # 本地临时区（不入库）：构建产物、大压缩包、原始 dump
├── secrets-plain/         # 本机解密隔离区（不入库，权限收紧）
└── secrets-local/         # 本地跳过机密隔离区（不入库、绝不上云，权限收紧）
```

### 3.2 四层内容治理矩阵

| 内容层级 | 存放目录 | 是否跨机同步 | 体积与格式约束 | 生命周期治理 |
|---|---|---|---|---|
| **持久上下文** | `STATE.md`、`plans/`、`notes/`、`archive/` | 是（明文 Git 版本化） | 纯文本/Markdown；`STATE.md` 超 150 行触发精简提醒；写入前执行明文密钥扫描拦截 | 阶段结束后归档至 `archive/` |
| **活跃证据** | `evidence/` | 是（随当前工程分支同步） | 单文件默认 `<= 5 MB`、单工程活跃区默认 `<= 30 MB`（可配） | 写入时强制绑定 `phaseId`；阶段关闭或同步前强制提醒降级至 `scratch/` 或删除 |
| **本地临时区** | `scratch/` | 否（`.gitignore` 永久忽略） | 无同步体积负担 | 留在各机本地，支持一键清空 |
| **加密凭据** | `secrets/*.invsec`（入库）<br>`secrets-plain/`（本机） | 密文同步，明文仅本机 | 逐文件 AES-256-GCM 信封加密；本机目录权限 `0600` / 当前用户 ACL | MCP 默认仅暴露索引与路径，严禁明文写入普通文档 |

### 3.3 `manifest.json` 核心结构

```json
{
  "schemaVersion": 1,
  "projectId": "procmaid-a3f1",
  "relPath": "Projects/Tool/ProcMaid",
  "anchor": {
    "branch": "main",
    "isUnborn": false,
    "commitSha": "9f8e7d6c5b4a3210...",
    "shortSha": "9f8e7d6",
    "commitTimeUtc": "2026-12-04T09:10:00Z",
    "deviceId": "dev-win-01",
    "deviceName": "Desktop-Win",
    "capturedAtUtc": "2026-12-04T09:12:00Z",
    "dirty": false
  },
  "phases": [
    { "id": "phase-2.4", "title": "列框架与性能验证", "status": "active" }
  ],
  "evidence": [
    {
      "path": "evidence/bench-verify.ps1",
      "phaseId": "phase-2.4",
      "purpose": "滚动帧率对比验证脚本",
      "addedAtUtc": "2026-12-04T08:30:00Z"
    }
  ],
  "syncAlerts": [
    {
      "id": "alert-20261204-01",
      "kind": "MissingAnchorCommit",
      "targetDeviceId": "dev-win-01",
      "targetDeviceName": "Desktop-Win",
      "createdByDeviceName": "Laptop-Linux",
      "anchorCommitSha": "9f8e7d6c5b4a3210...",
      "message": "origin 缺少锚点提交，请回到 Desktop-Win 补推代码",
      "createdAtUtc": "2026-12-04T11:00:00Z",
      "resolved": false
    }
  ]
}
```

---

## 4. 四方同步状态机与冲突判定矩阵

同步由用户主动触发（单工程或批量），每次校验同时观测四个来源：**本机代码仓库（Local Repo）**、**代码远端（Repo Remote / `origin`）**、**本机工程上下文（Local Context）**、**基准远端（Vault Remote）**。

### 4.1 推送前置检查（Push / 离开本机前）

| 检查项 | 异常状态 | 默认行为 | 可选动作 / 逃生口 |
|---|---|---|---|
| 未消警 `Sync Alert` | 目标指向本机的告警未解决 | **阻断推送** | 引导先补推代码或处理分叉并消警 |
| 本机分支与锚点分支不一致 | `localRepo.Branch != anchor.Branch` | **阻断推送** | CLI 可传 `--allow-branch-switch`（或配置 `sync.branchSwitchPush = auto`）；TUI 默认弹窗确认将锚点切换至当前分支（仍校验同分支分叉、脏工作区、未推代码、远端上下文领先与防泄漏）；新分支上游若仍指向异名主分支，代推时安全执行 `git push -u origin <当前分支>` |
| 本机代码工作区 | 存在未 commit 修改 | **阻断推送** | 先 `git commit`；极端情况可经显式 `--allow-dirty` 或 TUI 二次确认放行，并在锚点记录 `dirty: true` |
| 本机代码提交状态 | 领先 `origin`（已 commit 未 push） | **阻断推送** | CLI 提示用户自行 `git push`（可传 `--push-repo` 显式授权）；TUI 提供确认按钮“先执行 `git push` 再推上下文” |
| 基准远端上下文更新 | 基准远端分支存在本机未拉取的新提交 | **阻断推送** | 先执行 Pull/合并流程再推送 |
| 活跃证据治理 | 存在归属已关闭阶段或超体积的 `evidence/` 文件 | **拦截提醒** | TUI 一键移入本机 `scratch/`、删除或续绑至当前活跃阶段 |
| 明文凭据泄漏检查 | 持久上下文或活跃证据命中已知凭据值或高危密钥模式 | **硬阻断** | 全链路定位具体文件、行号、规则与打码片段；开发者可在审阅后转为**加密凭据**、批准跨设备指纹**泄漏豁免**（高危已知真实凭据需二次强确认），或标记**本地跳过机密**自动迁至 `secrets-local/` 绝不上云 |
| 代码未变但上下文有改 | `HEAD == anchor.commitSha` 且上下文有改动 | **正常放行** | 仅推送上下文分支并刷新锚点时间（支持纯调研/规划） |

### 4.2 拉取前置检查（Pull / 切换至本机前）

| 四方状态组合 | 判定结果 | 默认行为 | 可选动作 / Agent 协助 |
|---|---|---|---|
| 锚点提交在 `origin` 中不存在（且本机也没有） | `MissingAnchor`（源机漏 push 或强推） | **阻断拉取**，标红源设备名与缺失提交 | 写入 **Sync Alert** 并选择“暂停”或“只读/规划继续” |
| 本机代码与锚点分支不一致 | `BranchMismatch` | **阻断拉取** | 展示双端分支与提交，指引切换分支后再同步；若需留在当前分支仅拉取工程上下文，可传 `--skip-code --allow-branch-switch`（或在 TUI 确认仅拉取上下文） |
| 本机代码工作区脏且 `origin` 有新提交 | `DirtyConflict` | **阻断拉取** | 提示先 `git commit` 或 `git stash` |
| 本机代码与 `origin` 均有独立新提交 | `RepoDiverged`（代码分叉） | **阻断拉取** | 手动处理，或唤起**无头 Agent 只读诊断**输出冲突风险与建议步骤（不越权写代码仓） |
| 锚点存在、工作区干净、本机代码严格落后于 `origin` | `FastForwardReady` | 自动执行 `git pull --ff-only` 并同步上下文 | 完成后自动静默解密本机凭据 |
| 基准远端上下文领先且本机上下文无未提交修改 | `ContextFastForward` | 自动快进上下文分支并更新本机凭据 | 无需人工干预 |
| 本机与基准远端上下文均修改了同一文档且 Git 无法自动合并 | `ContextConflict` | **暂停进入冲突视图** | 选用本机 / 选用远端 / 外部编辑器解决 / **交由无头 Agent 读取 base/ours/theirs 生成语义合并稿，经用户确认 diff 后落盘** |
| 存在指向本机的未决 `Sync Alert` | `AlertIntercepted` | 顶部红条置顶拦截 | 引导补推或解决分叉，验证对齐后自动标记 `resolved: true` 并推送消警 |

---

## 5. 内置 stdio MCP Server 契约

Inver 通过 `inver mcp` 以标准 stdio JSON-RPC 2.0 暴露工具集，AI Agent 通过传入 `projectPath`（当前工程路径或任意子路径）由 Inver 自动解析归属的**受管工程**与**工程上下文**，无需直接访问外部磁盘路径。

| 工具名 | 职责 | 服务端硬护栏 |
|---|---|---|
| `inver_bootstrap` | 低 Token 启动复原：返回锚点对齐状态、未决 `Sync Alert`、`STATE.md` 全文、活跃阶段、目录文件标题索引与凭据名列表 | 强制轻量输出，避免全量倾倒所有文档 |
| `inver_list` | 按目录（`plans`/`notes`/`archive`/`evidence`）列出文件、大小、更新时间与所属阶段 | 仅限受管上下文空间内 |
| `inver_read` | 按相对路径读取指定文档（支持行范围分片读取） | 禁止越出上下文目录，禁止读取 `secrets-plain/` 明文 |
| `inver_write` | 创建或更新 `STATE.md`、`plans/*`、`notes/*` | 写入前执行明文凭据与高危密钥正则扫描；`STATE.md` 超 150 行返回精简告警 |
| `inver_search` | 在当前工程的持久上下文内进行关键词全文检索 | 排除 `secrets/`、`secrets-plain/` 与 `scratch/` |
| `inver_archive` | 将已完结的计划或笔记移至 `archive/` 并记录归档时间 | 自动校验源路径归属 |
| `inver_phase_update` | 新增或切换当前活跃阶段（`manifest.json`） | 保持阶段 ID 唯一且规范 |
| `inver_phase_close` | 关闭指定阶段并触发收尾校验 | 若该阶段仍有未处置的 `evidence/` 文件，拒绝直接静默关闭并返回待处置清单 |
| `inver_evidence_register` | 写入或登记**活跃证据**文件 | 强制要求 `phaseId` 与 `purpose`；校验单文件 `<= 5 MB` 与总量上限；同步做密钥防泄漏检查 |
| `inver_evidence_demote` | 将指定活跃证据降级移入本机 `scratch/`（退出跨机同步） | 从 `evidence/` 移除并更新台账，文件保留在本机供随时回看 |
| `inver_evidence_clean` | 删除不再需要的活跃证据文件 | 同步移除文件与 `manifest.json` 台账项 |
| `inver_secret_list` | 列出本工程已登记的**加密凭据**元信息（名称、说明、更新时间、本机解密隔离路径） | **默认不返回明文内容**，防止密钥进入模型上下文与会话日志 |
| `inver_sync_status` | 只读查询当前工程的四方同步状态、锚点偏差与活跃 `Sync Alert` | 纯只读，绝不代执行 Git 写操作 |

### 5.1 进程解耦、自动拉起 TUI 与并发安全

- **独立生命周期（关闭 TUI 不影响 MCP）**：`inver mcp` 由 AI Agent 自身作为 stdio 子进程托管，`inver` TUI 则是独立终端窗口中的另一进程。开发途中用户随时关闭 TUI 窗口不会终止 `inver mcp`，Agent 的全部上下文工具持续可用。
- **单实例检测与自动拉起**：
  - 运行中的 Inver TUI 持有跨平台单实例锁并监听本机轻量 IPC（Windows Named Pipe / Linux & macOS Unix Domain Socket）；
  - 当 `inver mcp` 随 Agent 启动时异步探测单实例状态：若 TUI 已运行，仅通过 IPC 通知其聚焦当前工程并刷新，绝不重复弹窗；若未运行且 `autoLaunchTui` 启用（默认 `always`，可选 `on-attention` 或 `off`），则在独立终端窗口异步拉起 `inver --focus <project-id>`（Windows 优先 `wt.exe` 降级 `cmd /c start`，macOS 用系统默认终端，Linux 探测常见桌面终端）。
- **防打扰与环境护栏**：
  - Inver 自身拉起的无头初始化/冲突协助子进程注入 `INVER_HEADLESS_CHILD=1`，绝不触发套娃弹窗；
  - 单个 `inver mcp` 进程生命周期内至多自动拉起一次，用户手动关闭 TUI 后同一会话不会反复弹出；
  - 无桌面环境的纯 SSH 终端自动跳过弹窗，仅在 `inver_bootstrap` 返回值顶部呈现待同步/告警提示。
- **跨进程并发控制**：所有写操作（修改 `manifest.json`、工作树文件或 Git 提交）统一获取 `<VaultPath>/locks/<project-id>.lock` 工程级文件锁，确保前台 TUI 与后台多个 Agent 的 `inver mcp` 实例并发读写安全无损坏；MCP 完成写操作后若 TUI 在线，通过 IPC 顺手触发界面刷新。

---

## 6. 加密凭据（Sealed Secret）安全规范

### 6.1 信封加密结构

1. **主口令与密钥派生**：
   - 用户设定主口令 → 使用 **Argon2id**（内存 64 MiB、迭代 3 次、并行度 4、16 字节随机盐）派生 256-bit 包装密钥（KEK）。
   - 随机生成 256-bit 库数据密钥（VDK），用 KEK 以 AES-256-GCM 加密后写入 `meta` 分支的 `vault.meta.json`。
   - 可同时生成随机 256-bit 应急恢复密钥（Recovery Key，以易抄写格式展示一次），另存一份由恢复密钥包装的 VDK 副本，防止遗忘主口令。
   - **修改主口令**：只需用新 KEK 重新包装 VDK，无需重写任何工程分支的历史密文。
2. **逐文件加密格式（`.invsec`）**：
   - 每个凭据文件使用 VDK + 随机 96-bit Nonce + **AES-256-GCM** 加密，关联数据 `AAD = UTF8("inver:v1:" + projectId + ":" + secretRelPath)`，杜绝跨工程密文替换或路径篡改。
   - 文件采用自描述版本头：`magic("INVSEC")` + `version(uint16)` + `nonce(12B)` + `tag(16B)` + `ciphertext(...)`。
3. **跨平台密钥托管与无头退路**：
   - **桌面环境默认**：将解密后的 VDK 托管至 Windows Credential Manager / macOS Keychain / Linux Secret Service（`libsecret`），实现日常拉取/推送全自动无感加解密。
   - **无头 Linux / 无密钥链退路**：自动按序支持 `INVER_PASSPHRASE` 环境变量 → 交互式终端输入口令 → 用户显式启用的 `0600` 权限本地密钥文件（并在 CLI/TUI 明确标示“文件托管降级模式”）。
4. **防泄漏三态治理**：
   - 本机解密目录 `secrets-plain/` 与本地跳过目录 `secrets-local/` 均位于 `.gitignore` 忽略列表中，创建时收紧文件系统权限；
   - 防泄漏扫描器结合占位符/低熵过滤与结构化整文件凭据精准值提取减少误报；开发者审阅命中明细后可按三态处置：跨设备加密同步的**加密凭据**、写入 `manifest.json` 跨机同步指纹的**泄漏豁免**，以及仅存本机绝不上云的**本地跳过机密**；MCP 仅只读尊重已有豁免，绝不暴露自助豁免或跳过接口。

---

## 7. 规则挂载（Agent Binding）：注入、升级与无痕卸载

### 7.1 内置适配目标表

| AI Agent | 全局规则文件 | MCP 配置文件与格式 | 注入粒度 |
|---|---|---|---|
| **Antigravity** | `~/.gemini/GEMINI.md` | `~/.gemini/config/mcp_config.json`（JSON `mcpServers.inver`） | 仅增删 `inver` 节点 |
| **Claude Code** | `~/.claude/CLAUDE.md` | `~/.claude.json`（JSON `mcpServers.inver`） | 仅增删 `inver` 节点 |
| **Codex** | `~/.codex/AGENTS.md` | `~/.codex/config.toml`（TOML `[mcp_servers.inver]`） | 仅增删 `mcp_servers.inver` 段 |
| **自定义扩展** | 可在 `config.json` 追加 | 可选 JSON/TOML 路径映射 | 同上 |

### 7.2 标记块、双语模板与可逆操作原则

- 全局规则文件使用带版本号与语言标签的 HTML 注释界定边界（兼容历史无 `lang=` 标记的自动升级与无痕卸载），支持中英文两套高密度语义模板（`--lang zh-CN|en-US`，默认跟随全局语言配置）：
  ```markdown
  <!-- inver:rules:start version=3 lang=zh-CN -->
  # Inver 工程上下文规范
  - 定位与启动：Inver 托管受管工程的跨会话/跨设备上下文；开始或恢复任务先调 `inver_bootstrap`，再按需 `inver_read`（勿全量扫描；非受管工程报错则跳过）。
  - 同步与告警门禁：若 `inver_bootstrap` 返回未决同步告警或同步异常（如 `NeedPull`/`MissingAnchor`/`ContextConflict`），先告知用户处理，勿继续写入覆盖上下文。
  - 核实与维护：采信历史计划/笔记前须对照当前源码核实；通过 `inver_write` 维护精简的 `STATE.md`、`plans/*`、`notes/*`（完结后及时 `inver_archive`），勿在代码仓自建未跟踪上下文目录。
  - 证据轻量与收尾：仅用 `inver_evidence_register` 登记跨设备必需的轻量验证产物并绑定活跃阶段（构建产物、大日志与一次性调试文件勿登记）；阶段结束调 `inver_phase_close` 并降级或清理旧证据。
  - 入库边界：正式代码注释、提交信息与仓库文档禁止引用 Inver 上下文路径或内部阶段代号；定型的架构结论与接口规范回写正式文档后再归档。
  - 凭据隔离：敏感凭据仅用 `inver_secret_list` 查询本机路径，严禁将明文写入任何上下文文档或代码。
  <!-- inver:rules:end -->
  ```
  英文版本（`lang=en-US`）：
  ```markdown
  <!-- inver:rules:start version=3 lang=en-US -->
  # Inver Project Context Protocol
  - Scope & Bootstrap: Inver manages cross-session/cross-device Context Space for Managed Projects; start or resume work via `inver_bootstrap`, then `inver_read` on demand (avoid full scans; skip if the repo is not managed).
  - Sync & Alert Gate: If `inver_bootstrap` reports unresolved Sync Alerts or non-aligned sync health (e.g. `NeedPull`/`MissingAnchor`/`ContextConflict`), notify the user first instead of overwriting context.
  - Verify & Maintain: Verify conclusions from historical plans/notes against current source code before relying on them; maintain concise `STATE.md`, `plans/*`, and `notes/*` via `inver_write` (archive finished items via `inver_archive`), and never create untracked context folders in the code repo.
  - Lightweight Evidence & Phase Close: Register only lightweight cross-device verification artifacts bound to an active phase via `inver_evidence_register` (never build outputs, bulky logs, or throwaway files); close phases via `inver_phase_close` after demoting or cleaning stale evidence.
  - Repo Boundary: Never reference Inver context paths or internal phase IDs in committed code comments, commit messages, or repo docs; write finalized architecture decisions and interface rules back to formal repo docs before archiving.
  - Secret Isolation: Query local paths for Sealed Secrets via `inver_secret_list` only; never write plaintext secrets into context docs or code.
  <!-- inver:rules:end -->
  ```
- **幂等更新与跨语言切换**：重复注入检测到已有起止标记时原地替换标记块（支持版本升级或 `zh-CN` ↔ `en-US` 原地切换），绝不重复追加；目标文件不存在时自动创建父目录与文件。
- **无痕卸载（`inver rules eject`）**：精准剥离起止标记及自身引入的多余空行，绝不修改标记块之外的任何用户规则；同步从 MCP 配置文件中仅删除 `inver` 项（保留 Playwright 等其他 MCP 配置）；修改配置文件前自动写入同目录 `.inver.bak` 备份以便误操作回滚。
- **统一 i18n 资源与语言服务**：所有 CLI / TUI 文案、状态与同步消息、MCP 工具描述与注入规则正文统一存放在内嵌 JSON 语言包（`src/Inver.Core/Localization/Resources/<bcp47>.json`，默认提供 `zh-CN.json` 与 `en-US.json`，并支持外置 JSON 语言包扩展）中，由统一 `ILocalizationService` / `LocalizationService` 自动发现、规范化 BCP-47 代码与别名并按 `en-US` 回退；全局优先级为命令行 `--lang <bcp47>` > 环境变量 `INVER_LANG` > 本机 `config.json` 的 `language` > 操作系统 UI 区域性。

---

## 8. 静态体检评估与无头 Agent 编排

### 8.1 零 Token 静态体检与三级风险模型

在执行 `inver init` 调用任何 Agent 之前，Inver 在本地零 Token 扫描目标代码仓库，输出可解释的体检卡片：

| 评估维度 | 采集指标（忽略 `.git`、`bin`、`obj`、`node_modules`、`target` 等构建目录） |
|---|---|
| **代码体量** | 有效源码文件数、有效代码行数（LOC）、顶级与二级目录数量、主要编程语言占比 |
| **结构与文档清晰度** | 是否存在 `README` / 架构文档 / 术语表、是否存在自动化测试目录、单文件超 1000 行的比例、根目录杂乱文件数 |
| **Git 历史线索** | 总提交数、近 30 天提交频率、近期提交说明平均信息量 |

**三级风险判定（默认阈值可在 `config.json` 调整）**：
- **绿色（低风险）**：源码 `< 20,000 LOC` 且文件 `< 200`，直接展示摘要并进入全量初始化；
- **黄色（中风险）**：`20,000 ~ 80,000 LOC` 或缺少基础 README/文档，提示预计读取范围后供用户确认；
- **红色（高 Token 风险预警）**：满足“`> 80,000 LOC`（或 `> 600` 源码文件）且清晰度评分偏低（缺少 README/架构文档、或超大文件占比高、或目录扁平杂乱）”→ **强制弹窗预警**，提供三选一：
  1. `继续全量深度初始化`
  2. `切换为轻量初始化`（向 Agent 下发硬约束：仅读根目录结构、关键入口文件、最近 30 条 Git 提交与用户问答生成初始 `STATE.md` 与架构概览，严禁全仓地毯式扫描）
  3. `取消`

### 8.2 统一无头驱动接口（`IAgentRunner`）

Inver 通过统一驱动抽象封装本机已安装的三款主流 Agent CLI，均工作在非交互无头模式并解析结构化 JSON 事件流，实时推送到 TUI 对话与进度视图：

| Agent | 可执行文件 | 无头启动与多轮会话机制 | 安全边界约束 |
|---|---|---|---|
| **Antigravity** | `agy` | `agy -p --input-format stream-json --output-format stream-json`（单进程双向 NDJSON 多轮交互，支持 `--resume`） | 只读模式 + 临时加载/绑定 Inver MCP |
| **Claude Code** | `claude` | `claude -p --input-format stream-json --output-format stream-json`（单进程双向 NDJSON 多轮交互，支持 `--resume`） | 仅放行只读工具与 `inver` MCP 工具 |
| **Codex** | `codex` | 首轮 `codex exec --sandbox read-only --json`，后续轮次 `codex exec resume <session_id> --json` | `--sandbox read-only` + Inver MCP 写上下文 |

---

## 9. TUI 界面、CLI 参考与一键安装分发

### 9.1 Terminal.Gui v2 主控制台布局蓝图

无参数运行 `inver` 进入全屏交互式 TUI：

```text
┌─ Inver v1.0 | Device: Desktop-Win | Mode: Synced (git@host:user/inver-vault.git) ─────────────┐
│ [!] SYNC ALERT (1): Projects/Tool/ProcMaid - Laptop-Linux 标记锚点 9f8e7d6 尚未推至 origin     │
├─────────────────────────────┬─────────────────────────────────────────────────────────────────┤
│ 受管工程 (6)                 │ 工程详情: Projects/Tool/ProcMaid  [branch: main]                 │
│ ─────────────────────────── │ ─────────────────────────────────────────────────────────────── │
│ [!] Tool/ProcMaid           │ 代码仓 (Local)   : main @ 9f8e7d6 (领先 origin 2 提交 - 未push)  │
│ [↓] BotProjects/Shinano     │ 代码远端 (origin): main @ 4c21a09                                │
│ [↑] BotProjects/Sora        │ 本地上下文        : 干净 (锚点: 9f8e7d6 | 2026-12-04 09:12)      │
│ [✓] Hsin                    │ 基准远端 (ctx/..) : 存在 1 条来自 Laptop-Linux 的告警             │
│ [⚡] Tool/Aemeath            │ 活跃证据 (2)      : [⚠] 1 个文件所属阶段已完结，建议清理/降级     │
│ [✓] YukariService           │ 加密凭据 (3)      : 已解锁 (Windows Credential Manager)          │
│                             │ ─────────────────────────────────────────────────────────────── │
│                             │ 建议动作: 请先将 ProcMaid 代码 push 到 origin，再推送上下文        │
├─────────────────────────────┴─────────────────────────────────────────────────────────────────┤
│ Sc̲an S̲ync P̲ull Pu̲sh Al̲l I̲nit B̲lank Im̲port C̲onflict Se̲cret R̲ules Co̲nfig F5 Refresh Q̲uit │
└─────────────────────────────────────────────────────────────────────────────────────────────┘
```

- 全局默认启用 `Dark` 深色主题（可在 `Co̲nfig` 中切换），主界面右侧详情与操作日志支持自动换行不截断；底部快捷栏统一采用词内单字母下划线展示（`Se̲cret` 静默兼容旧键 `K`，功能键保留 `F5 Refresh`）。
- 远端同步模式下启动 TUI 先秒开加载本机状态，随后默认在后台以短超时单次双向同步**基准远端**的**工程注册表**（`meta`）与全部上下文远端引用（不阻塞快捷键操作，可在 `Co̲nfig` 的 `sync.autoSyncMetaOnStartup` 关闭；断网优雅降级并记录活动日志）。`Sc̲an`、`Al̲l` 批量同步、CLI `scan` / `pull` / `push` / `sync` 以及 MCP `inver_bootstrap` 未命中本地注册表时同样自动回源同步**工程注册表**。
- 触发 **Init / Import 重构 / Conflict Agent 协助** 时弹出**无头 Agent 托管会话窗**：输出区基于 `Terminal.Gui` 原生 `Markdown` 控件与 `Markdig` `UseCjkFriendlyEmphasis()` 渲染（禁用横向滚动、中文精确折行、80ms 节流与智能滚底），工作期间展示动态 `SpinnerView` 图标与实时动作/耗时；下方提供 4 行可滚动多行输入区（`Enter` 发送，`Shift+Enter` / `Ctrl+Enter` / `Ctrl+J` 换行，支持 `/done`、`/exit`、`/quit` 或 `Esc` 结束）。
- 独立 **`Co̲nfig`** 中心集中配置**代码仓辅助推送**策略（`ask`/`auto`/`off`）、脏工作区策略、过期证据策略、分支切换更新锚点策略（`ask`/`auto`/`off`）、拉取快进代码开关、启动自动同步工程注册表开关、默认无头 Agent、主题、语言、自动拉起、TUI 自动版本检查（`update.autoCheck`）、扫描深度、终端驱动与 7 项阈值并即时生效，并可在顶部直达「版本与更新」弹窗；主窗口按 **`V`** 同样可随时打开「版本与更新」弹窗执行检查与原地升级。
- TUI 启动后同步执行两项非阻塞辅助检测：纯本地检测已挂载 AI Agent 规则块是否过时（仅提醒 `RulesInstalled && !RulesUpToDate`），以及按 `update.autoCheck`（默认 `auto`，纯本地保密模式不外联）与 24 小时冷却缓存执行后台版本检查；顶部横幅严格遵守「未决跨机**同步告警** > 新版本 / 规则待更新」优先级，窗口标题栏保留紧凑徽标（`[↑vX.Y.Z]` / `[R↑]`），按 `R` 进入规则弹窗时自动标注并预勾选待升级的已挂载 Agent。
- **`Se̲cret`** 窗口集成凭据初始化/解锁/换口令/物化/新建多行/添加现有文件（附整文件加密警示）/删除，以及**泄漏豁免**与**本地跳过机密**审阅撤销。
- 左侧主列表仅展示已纳管的**受管工程**，按规范化相对路径与工程 ID 防重；扫描发现的未纳管仓库仅出现在 `Sc̲an` 勾选弹窗中（默认全不选，0 项勾选时禁用确认）。详情面板健康状态统一按 `[徽章] <单词> — <双语说明>` 展示，并在 `打开上下文目录 [F]` 旁并排提供 `移动工程 [T]` 按钮。状态徽章约定：`[✓]` 已对齐、`[→]` 远端已迁移待同步搬迁本机目录、`[↓]` 需拉取、`[↑]` 需推送、`[⚡]` 存在冲突、`[!]` 存在 Sync Alert 或阻断异常、`[○]` 已纳管待初始化、`[未克隆]` 本机缺少代码仓。

### 9.2 CLI 子命令总表

完整命令语法、全部可选参数、环境变量与示例见 [docs/CLI_MANUAL.md](./CLI_MANUAL.md)。

| 命令 | 用途 |
|---|---|
| `inver [--lang <code>] [--focus <project>]` / `inver tui` | 启动 Terminal.Gui v2 交互式主界面（可选直接聚焦到指定受管工程） |
| `inver setup` | 幂等初始化或更新本机配置与基准库（支持远端同步或 `--local` 纯本地模式，自动适配 SHA-1/SHA-256 仓库） |
| `inver config list\|get\|set\|reset` | 与 TUI `Co̲nfig` 共用键名与校验规则，管理同步授权策略、运行偏好与阈值 |
| `inver doctor` | 检查 `git`、本机配置、密钥链/退路状态、已装 Agent CLI 及规则挂载健康度 |
| `inver scan [--depth <n>]` | 扫描**开发根目录**下的 Git 仓库并标示已纳管与未纳管状态 |
| `inver project add\|blank\|clone\|move <path-or-id> [target]` | 纳管新工程（含零提交仓库）、创建零 Token 空白骨架、按注册表 `repoUrl` 补克隆缺失工程，或跨目录迁移受管工程并同步轨迹 |
| `inver init <target>` | 执行本地零 Token 静态体检、三级风险预警与托管无头 Agent 问答初始化 |
| `inver import <target> --from <dir>` | 通用外部文档目录预分类、防泄漏安全快速导入（`--fast`）或无头 Agent 语义整理 |
| `inver status [project] [--fetch] [--json]` | 输出全部或指定受管工程的四方状态汇总 |
| `inver pull [project] [--skip-code]` | 拉取基准远端并协同快进对齐本地代码仓、上下文与加密凭据 |
| `inver push [project]` | 校验过期证据与防泄漏后刷新锚点并推送工程上下文（纯本地模式下为创建本地检查点） |
| `inver sync [project]` | 按四方同步状态机智能判定并执行安全双向对齐 |
| `inver alert list\|record` | 查看未决跨机同步告警，或为缺失代码锚点记录跨机告警 |
| `inver conflict list\|resolve\|assist` | 查看上下文冲突、按 `--ours`/`--theirs` 解决冲突，或启动无头 Agent 协助 |
| `inver secret status\|init\|unlock\|passwd\|list\|add\|rm\|materialize` | 查看加密/解锁态、启用 E2EE、解锁密钥链、轮换主口令、管理并物化加密凭据 |
| `inver leak list\|allow\|skip-local\|revoke` | 审阅、批准与撤销跨机**泄漏豁免**及纯本机**本地跳过机密** |
| `inver rules status\|inject\|eject [--agent <alias\|all>] [--lang <code>]` | 管理多 Agent 全局规则标记块（支持跨语言原地切换与 `status --json`）与 MCP 配置挂载/无痕卸载 |
| `inver update [--check] [--version <ver>] [--prerelease] [--source <url>]` | 检查新版本并经强制 `SHA256SUMS.txt` 校验与新二进制自检后原地安全替换可执行文件 |
| `inver mcp` | 启动标准 stdio MCP Server（由各 AI Agent 自动拉起） |

### 9.3 跨平台分发、自更新与一键安装脚本

发布产物通过 GitHub Actions 与公开 GitHub Releases（`Hoshikawa-Kaguya/Inver`）面向 6 个目标平台直接分发 .NET 10 **独立单文件可执行程序（Self-Contained Single File）**与统一校验清单 `SHA256SUMS.txt`，目标机器无需预装 .NET Runtime：
- `win-x64`、`win-arm64`（`inver-win-x64.exe` / `inver-win-arm64.exe`）
- `linux-x64`、`linux-arm64`（`inver-linux-x64` / `inver-linux-arm64`）
- `osx-x64`、`osx-arm64`（`inver-osx-x64` / `inver-osx-arm64`）

提供仓库自带的一键安装与首次初始化脚本（默认从官方 GitHub Releases 下载并强制校验 `SHA256SUMS.txt`，支持指定版本与本机离线目录安装；在全新未初始化设备上交互引导 `inver setup` → 可选 `inver rules inject` → `inver doctor`，已有 `config.json` 时只替换二进制）：
- **Windows（`scripts/install.ps1`）**：
  - 远端一键安装：`irm https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.ps1 | iex`
  - 本机离线安装：`.\scripts\install.ps1 -FromLocal .\artifacts\win-x64`
  - 行为：强制校验 SHA-256、兼容运行中 `inver.exe` 重命名替换至 `%LOCALAPPDATA%\Inver\bin\inver.exe`、幂等写入当前用户 `PATH`、核验 `inver --version` 并按需引导首次初始化；同时提供 `scripts/uninstall.ps1`。
- **Linux / macOS（`scripts/install.sh`）**：
  - 远端一键安装：`curl -fsSL https://raw.githubusercontent.com/Hoshikawa-Kaguya/Inver/master/scripts/install.sh | sh`
  - 本机离线安装：`./scripts/install.sh --from-local ./artifacts/linux-x64`
  - 行为：自动检测 OS 与架构、强制校验 SHA-256、原子安装至 `~/.local/bin/inver` 并赋可执行权限、配置 shell profile `PATH`、核验 `inver --version` 并在交互终端从 `/dev/tty` 引导首次初始化；同时提供 `scripts/uninstall.sh`。

---

## 10. .NET 10 解决方案架构与分阶段实现路线

### 10.1 解决方案模块分层

```text
Inver.slnx
├── src/
│   ├── Inver.Core/           # 领域模型、配置、注册表、目录契约、状态机、静态体检、防泄漏扫描
│   ├── Inver.Git/            # Git CLI 封装、裸仓与 Worktree 托管、孤儿分支管理、四方状态探测、冲突读写
│   ├── Inver.Security/       # 信封加密（Argon2id + AES-256-GCM）、.invsec 编解码、跨平台密钥链与无头退路
│   ├── Inver.Rules/          # 多 Agent 规则标记块注入/升级/卸载、JSON/TOML MCP 局部补丁与备份
│   ├── Inver.Agents/         # IAgentRunner 抽象、Antigravity / Claude Code / Codex 无头 JSON 流适配器
│   ├── Inver.Mcp/            # stdio MCP Server 实现与全部工具处理器（协议级护栏与证据生命周期校验）
│   └── Inver.App/            # 统一单文件入口：CLI 命令路由（System.CommandLine）+ Terminal.Gui v2 交互界面
├── scripts/
│   ├── install.ps1 / uninstall.ps1
│   └── install.sh  / uninstall.sh
└── tests/
    ├── Inver.Core.Tests/     # 状态机矩阵、防泄漏扫描、体检评分、目录契约、规则补丁与回滚测试
    ├── Inver.Git.Tests/      # 真实临时 Git 仓库集成测试（孤儿分支、分叉、漏 push、Sync Alert、三方冲突）
    └── Inver.Security.Tests/ # 信封加解密、AAD 篡改拒绝、主口令轮换与恢复密钥测试
```

### 10.2 分阶段实现路线

1. **阶段 1 — 工程脚手架、核心模型与 Git 孤儿分支引擎**：搭建 `.NET 10` 解决方案、编码规范与基础设施，实现配置模型、基准库裸仓 + 孤儿分支 + Worktree 托管、`manifest.json` 与四方状态探测，配齐真实 Git 集成测试。
2. **阶段 2 — 同步状态机、Sync Alert 与加密凭据（E2EE）**：实现完整 Push/Pull/Sync 状态机、Sync Alert 记账与回源消警、Argon2id + AES-256-GCM 信封加密与跨平台密钥链（含无头退路）、明文防泄漏扫描器。
3. **阶段 3 — 内置 stdio MCP Server 与多 Agent 规则挂载**：实现 `inver mcp` 全套工具及活跃证据阶段收尾硬约束；实现 Antigravity / Claude Code / Codex 规则标记块与 MCP 配置的幂等注入、升级与无痕卸载。
4. **阶段 4 — 静态体检、通用导入与无头 Agent 编排**：实现零 Token 静态体检与三级预警、`inver import` 预分类与迁移、以及 `agy` / `claude` / `codex` 三款无头 JSON 流多轮驱动器（覆盖初始化、规范化重构与冲突协助）。
5. **阶段 5 — Terminal.Gui v2 TUI 主面板、一键安装脚本与自举验证**：完成 TUI 全功能面板与流式交互窗、`inver doctor`、单文件发布与 `install.ps1` / `install.sh` 一键安装脚本，并完成跨平台验收与个人本地工程自举迁移。
