using System.Collections.Frozen;

namespace Inver.Core.Localization;

/// <summary>
/// 内置单文件友好的中英文双语词条表，采用 <see cref="FrozenDictionary{TKey, TValue}"/> 提供零反射 O(1) 查找。
/// </summary>
public static class LocalizationCatalog
{
    /// <summary>
    /// 简体中文（zh-CN）完整词条表。
    /// </summary>
    public static FrozenDictionary<string, string> ZhCn { get; } = BuildZhCn().ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// 英文（en-US）完整词条表。
    /// </summary>
    public static FrozenDictionary<string, string> EnUs { get; } = BuildEnUs().ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// 根据已解析语言获取对应词条表。
    /// </summary>
    /// <param name="language">目标语言。</param>
    /// <returns>只读冻结词条字典。</returns>
    public static FrozenDictionary<string, string> GetCatalog(ResolvedLanguage language) => language switch
    {
        ResolvedLanguage.ZhCn => ZhCn,
        ResolvedLanguage.EnUs => EnUs,
        _ => EnUs,
    };

    private static Dictionary<string, string> BuildZhCn() => new(StringComparer.Ordinal)
    {
        // CLI 通用与帮助
        ["cli.banner"] = "Inver (逆元) v{0} — 跨设备、多 Agent 工程上下文同步与版本治理工具",
        ["cli.usage.header"] = "用法: inver [--lang zh|en] <command> [options]",
        ["cli.usage.commands"] = "可用命令:",
        ["cli.usage.setup"] = "  setup [options]             初始化本机配置与基准库（支持 --dev-root / --vault-path / --remote / --local / --device-name / --lang）",
        ["cli.usage.doctor"] = "  doctor                      体检本机 git、配置、基准库、密钥链与主流 Agent CLI 挂载状态",
        ["cli.usage.scan"] = "  scan [--depth <n>]          扫描开发根目录下的本地 Git 仓库并展示纳管状态",
        ["cli.usage.project.add"] = "  project add <path>          将指定工程纳入基准库注册表（待初始化）",
        ["cli.usage.project.blank"] = "  project blank <path-or-id>  为受管工程创建独立孤儿分支与零 Token 空白规范骨架",
        ["cli.usage.project.clone"] = "  project clone <path-or-id>  按注册表记录的 repoUrl 一键克隆本机缺失的受管工程",
        ["cli.usage.status"] = "  status [target] [options]   查看全部或单个受管工程的四方状态（支持 --fetch / --json）",
        ["cli.usage.pull"] = "  pull [target] [options]     拉取基准远端、对齐代码并静默解密本机凭据",
        ["cli.usage.push"] = "  push [target] [options]     校验前置护栏、防泄漏扫描后推送工程上下文",
        ["cli.usage.sync"] = "  sync [target] [options]     智能判定并执行安全的双向同步",
        ["cli.usage.alert"] = "  alert <list|record>         查看或写入跨机同步告警（Sync Alert）",
        ["cli.usage.conflict"] = "  conflict <list|resolve>     查看三方上下文冲突并按策略解决",
        ["cli.usage.secret"] = "  secret <subcommand>         管理 E2EE 加密凭据、解锁系统密钥链与轮换主口令",
        ["cli.usage.rules"] = "  rules <status|inject|eject> 管理 Antigravity / Claude Code / Codex 规则挂载与 MCP 注册（支持 --lang zh|en）",
        ["cli.usage.mcp"] = "  mcp                         启动内置 stdio MCP Server（供各 AI Agent 自动调用）",
        ["cli.usage.version"] = "  --version, -v               显示版本号",
        ["cli.usage.help"] = "  --help, -h                  显示帮助",
        ["cli.error.prefix"] = "[Inver] 错误: {0}",
        ["cli.error.unknown_command"] = "[Inver] 未知命令: {0}",
        ["cli.error.not_initialized"] = "尚未初始化本机配置，请先运行 `inver setup`。",

        // Doctor 体检
        ["doctor.title"] = "=== Inver 环境体检 ===",
        ["doctor.git.missing"] = "[失败] Git          : 未找到 git 命令，请先安装 Git 并加入 PATH",
        ["doctor.git.ok"] = "[正常] Git          : {0}",
        ["doctor.config.missing"] = "[提示] 本机配置     : 尚未初始化（预期路径：{0}），请运行 inver setup",
        ["doctor.config.invalid"] = "[失败] 本机配置     : 无法解析 {0}",
        ["doctor.config.ok"] = "[正常] 本机配置     : 设备={0} | 模式={1} | 语言={2}",
        ["doctor.devroot"] = "[正常] 开发根目录   : {0}（存在={1}）",
        ["doctor.vault"] = "[正常] 基准库目录   : {0}（裸仓存在={1}）",
        ["doctor.keystore"] = "[{0}] 密钥托管后端 : {1} — {2}",
        ["doctor.agents.header"] = "--- 本机 AI Agent CLI 与规则挂载探测 ---",
        ["doctor.agents.ready"] = "[已就绪] {0}",
        ["doctor.agents.missing"] = "[未安装]",
        ["doctor.agents.binding"] = "挂载状态: 规则={0}, MCP={1}",
        ["doctor.mode.local"] = "纯本地模式",
        ["doctor.mode.synced"] = "远端同步 ({0})",
        ["doctor.state.ok"] = "正常",
        ["doctor.state.warn"] = "提醒",

        // Rules 挂载
        ["rules.usage"] = "用法: inver rules <status|inject|eject> [--agent agy|claude|codex|all] [--lang zh|en] [--command <inver路径>]",
        ["rules.unknown_sub"] = "[Inver] 未知 rules 子命令: {0}",
        ["rules.status.header"] = "=== AI Agent 规则挂载与 MCP 状态 ===",
        ["rules.state.installed"] = "已挂载 v{0} ({1})",
        ["rules.state.outdated"] = "旧版本 v{0} ({1}，可升级)",
        ["rules.state.none"] = "未挂载",
        ["rules.mcp.registered"] = "已注册",
        ["rules.mcp.none"] = "未注册",
        ["rules.inject.done"] = "[Inver] 已完成规则与 MCP 挂载（语言: {0}，命令: {1}）:",
        ["rules.eject.done"] = "[Inver] 已执行无痕规则与 MCP 卸载:",
        ["rules.action.updated"] = "已更新/写入",
        ["rules.action.uptodate"] = "已是最新",
        ["rules.action.removed"] = "已移除",
        ["rules.action.absent"] = "未发现",

        // 四方状态评估
        ["status.missing_local_repo.summary"] = "本机尚未克隆该受管工程",
        ["status.missing_local_repo.action_manual"] = "请先将代码仓库克隆至 {0}",
        ["status.missing_local_repo.action_clone"] = "可执行 inver project clone {0} 按相对路径一键补克隆",
        ["status.invalid_repo.default_reason"] = "目录不是有效的 Git 仓库",
        ["status.invalid_repo.action"] = "请确认该目录已初始化 Git 仓库并至少包含一次提交",
        ["status.pending_init.summary"] = "已纳管但尚未初始化工程上下文",
        ["status.pending_init.action"] = "可选择 Init（体检问答初始化）、Import（导入已有目录）或 Blank（创建空白骨架）",
        ["status.context_conflict.summary"] = "工程上下文存在未解决的 Git 合并冲突",
        ["status.context_conflict.action"] = "请进入冲突视图选择保留本机、采用远端、手动合并或交由 Agent 协助合并",
        ["status.alert_intercepted.summary"] = "存在 {0} 条指向本机的未决同步告警：{1}",
        ["status.alert_intercepted.action"] = "请优先在本机补推代码或处理分叉，对齐后将自动消警",
        ["status.missing_anchor.summary"] = "锚点提交 {0}（来源：{1}）在代码远端缺失，疑似源设备未执行 git push",
        ["status.missing_anchor.action"] = "可写入跨机 Sync Alert 记账，待回到源设备补推代码后再对齐",
        ["status.branch_mismatch.summary"] = "分支不一致（本机：{0}，上下文锚点：{1}）",
        ["status.branch_mismatch.action"] = "请先核对工作进度并将本机分支切换至 {0}，或确认在当前分支重新更新锚点",
        ["status.repo_diverged.summary"] = "代码仓与远端分叉（领先 {0} 提交，落后 {1} 提交）",
        ["status.repo_diverged.action"] = "请先手动合并/变基，或在 TUI 唤起 Agent 只读诊断风险与建议步骤",
        ["status.dirty_conflict.summary"] = "本机代码存在未提交改动，且远端存在待拉取更新",
        ["status.dirty_conflict.action"] = "请先在代码仓库中 commit 或 stash 本地改动后再执行拉取",
        ["status.both_changed.summary"] = "本机与基准远端上下文均存在未同步改动",
        ["status.both_changed.action"] = "请先执行 Pull 尝试自动合并上下文，如遇冲突可由 Agent 协助合并",
        ["status.need_pull.action"] = "可执行 inver pull 安全快进对齐代码与上下文",
        ["status.aligned.summary"] = "代码与工程上下文已完全对齐",
        ["status.aligned.action"] = "可直接开始开发",
        ["status.part.repo_behind"] = "代码落后远端 {0} 提交",
        ["status.part.checkout_worktree"] = "本机尚未检出上下文工作树",
        ["status.part.context_behind"] = "上下文落后基准远端 {0} 提交",
        ["status.part.repo_dirty"] = "本机代码有未提交改动",
        ["status.part.repo_ahead"] = "代码领先远端 {0} 提交（未 push）",
        ["status.part.context_dirty"] = "本机上下文有未提交修改",
        ["status.part.context_ahead"] = "上下文领先基准远端 {0} 提交",
        ["status.part.anchor_behind"] = "代码锚点需刷新至最新 HEAD",
        ["status.push_action.commit"] = "请先在代码仓库执行 git commit，再执行 inver push",
        ["status.push_action.push_code"] = "请先在代码仓库执行 git push，再执行 inver push 推送上下文",
        ["status.push_action.local_checkpoint"] = "可执行 inver push 创建本地上下文检查点快照",
        ["status.push_action.push_context"] = "可执行 inver push 刷新锚点并推送工程上下文",

        // 同步结果与阻断文案
        ["sync.dirty_blocked"] = "本机代码仓库存在未提交改动，已阻断上下文推送以防代码与上下文脱节。",
        ["sync.dirty_hint"] = "请先执行 git commit，或在极端中途换机场景显式启用 --allow-dirty（锚点将标脏提醒）。",
        ["sync.unpushed_blocked"] = "本机代码领先代码远端 {0} 个提交且尚未 git push，已阻止推送上下文。",
        ["sync.unpushed_hint"] = "请先在代码仓库执行 git push，或传入 --push-repo 授权由 Inver 代执行代码推送。",
        ["sync.stale_evidence_blocked"] = "检测到 {0} 个归属已完结阶段的活跃证据文件尚未清理或降级至本地临时区。",
        ["sync.stale_evidence_hint"] = "请先清理/降级过期活跃证据，或使用 --ignore-stale-evidence 临时放行。",
        ["sync.leak_blocked"] = "明文凭据防泄漏检查拦截了推送：共发现 {0} 处疑似敏感信息。",
        ["sync.leak_hint"] = "请移除普通文档中的明文密钥，并通过 `inver secret add` 转存为加密凭据。",
        ["sync.push_uptodate"] = "工程上下文已是最新，无需推送。",
        ["sync.push_local_ok"] = "已在纯本地模式创建上下文检查点（锚点 {0}）",
        ["sync.push_remote_ok"] = "已推送工程上下文至基准远端（锚点 {0}）",
        ["sync.push_alerts_resolved_suffix"] = "，并自动消警 {0} 条跨机告警",
        ["sync.pull_uptodate"] = "代码与工程上下文无需拉取。",
        ["sync.aligned_ok"] = "代码与工程上下文已完全对齐。",
        ["sync.merged_and_pushed"] = "已完成上下文双向无冲突合并并推送至基准远端。",
        ["sync.alert_recorded"] = "已记录指向 {0} 的跨机同步告警（{1}），回到该设备时将第一时间拦截提醒。",

        // MCP 关键返回与提醒
        ["mcp.state_line_warning"] = "提醒：{0} 当前共 {1} 行，已超过推荐上限（{2} 行），请精简细节并将长篇内容移入 plans/ 或 notes/。",
        ["mcp.write_leak_blocked"] = "写入已拦截：检测到疑似明文密钥或已知凭据值，严禁将密钥写入普通上下文文档。",
        ["mcp.read_secret_blocked"] = "禁止通过 inver_read 读取加密凭据目录或本机明文隔离区；请使用 inver_secret_list 查询本地路径。",
        ["mcp.secret_list_note"] = "仅返回凭据索引与本机解密文件路径，严禁将凭据明文写入对话或普通上下文文档。",
        ["mcp.phase_close_blocked"] = "阶段 {0} 下仍有 {1} 个活跃证据文件未处置，禁止静默关闭阶段。",
        ["mcp.phase_close_action"] = "请先对下方每个文件调用 inver_evidence_demote（移入本机 scratch/）、inver_evidence_clean（删除）或重新登记到下一活跃阶段。",
    };

    private static Dictionary<string, string> BuildEnUs() => new(StringComparer.Ordinal)
    {
        // CLI general & usage
        ["cli.banner"] = "Inver v{0} — Cross-device, multi-agent project context synchronization & governance tool",
        ["cli.usage.header"] = "Usage: inver [--lang zh|en] <command> [options]",
        ["cli.usage.commands"] = "Commands:",
        ["cli.usage.setup"] = "  setup [options]             Initialize local config and Vault (--dev-root / --vault-path / --remote / --local / --device-name / --lang)",
        ["cli.usage.doctor"] = "  doctor                      Inspect local git, config, Vault, keyring, and AI Agent CLI bindings",
        ["cli.usage.scan"] = "  scan [--depth <n>]          Scan Dev Root for local Git repositories and enrollment status",
        ["cli.usage.project.add"] = "  project add <path>          Register a project in the Vault registry (pending init)",
        ["cli.usage.project.blank"] = "  project blank <path-or-id>  Create an isolated orphan branch and zero-token blank Context Space",
        ["cli.usage.project.clone"] = "  project clone <path-or-id>  Clone a missing Managed Project using its registered repoUrl",
        ["cli.usage.status"] = "  status [target] [options]   Show four-way status for all or one Managed Project (--fetch / --json)",
        ["cli.usage.pull"] = "  pull [target] [options]     Pull Vault Remote, fast-forward code, and materialize local secrets",
        ["cli.usage.push"] = "  push [target] [options]     Validate guards, scan leaks, and push Context Space",
        ["cli.usage.sync"] = "  sync [target] [options]     Automatically evaluate and perform safe bidirectional sync",
        ["cli.usage.alert"] = "  alert <list|record>         List or record cross-device Sync Alerts",
        ["cli.usage.conflict"] = "  conflict <list|resolve>     Inspect and resolve three-way Context Space merge conflicts",
        ["cli.usage.secret"] = "  secret <subcommand>         Manage E2EE Sealed Secrets, keyring unlock, and passphrase rotation",
        ["cli.usage.rules"] = "  rules <status|inject|eject> Manage Antigravity / Claude Code / Codex rule bindings & MCP registration (--lang zh|en)",
        ["cli.usage.mcp"] = "  mcp                         Start built-in stdio MCP Server (invoked automatically by AI Agents)",
        ["cli.usage.version"] = "  --version, -v               Show version",
        ["cli.usage.help"] = "  --help, -h                  Show help",
        ["cli.error.prefix"] = "[Inver] Error: {0}",
        ["cli.error.unknown_command"] = "[Inver] Unknown command: {0}",
        ["cli.error.not_initialized"] = "Local configuration is not initialized. Run `inver setup` first.",

        // Doctor
        ["doctor.title"] = "=== Inver Environment Doctor ===",
        ["doctor.git.missing"] = "[FAIL] Git           : git executable not found; install Git and add it to PATH",
        ["doctor.git.ok"] = "[OK]   Git           : {0}",
        ["doctor.config.missing"] = "[INFO] Local Config  : Not initialized (expected: {0}); run `inver setup`",
        ["doctor.config.invalid"] = "[FAIL] Local Config  : Failed to parse {0}",
        ["doctor.config.ok"] = "[OK]   Local Config  : Device={0} | Mode={1} | Language={2}",
        ["doctor.devroot"] = "[OK]   Dev Root      : {0} (exists={1})",
        ["doctor.vault"] = "[OK]   Vault Path    : {0} (bareRepoExists={1})",
        ["doctor.keystore"] = "[{0}] Keyring       : {1} — {2}",
        ["doctor.agents.header"] = "--- Local AI Agent CLIs & Bindings ---",
        ["doctor.agents.ready"] = "[READY] {0}",
        ["doctor.agents.missing"] = "[NOT FOUND]",
        ["doctor.agents.binding"] = "Binding: Rules={0}, MCP={1}",
        ["doctor.mode.local"] = "Local-Only Mode",
        ["doctor.mode.synced"] = "Synced ({0})",
        ["doctor.state.ok"] = "OK",
        ["doctor.state.warn"] = "WARN",

        // Rules
        ["rules.usage"] = "Usage: inver rules <status|inject|eject> [--agent agy|claude|codex|all] [--lang zh|en] [--command <inver-path>]",
        ["rules.unknown_sub"] = "[Inver] Unknown rules subcommand: {0}",
        ["rules.status.header"] = "=== AI Agent Rule Bindings & MCP Status ===",
        ["rules.state.installed"] = "Installed v{0} ({1})",
        ["rules.state.outdated"] = "Outdated v{0} ({1}, upgrade available)",
        ["rules.state.none"] = "Not installed",
        ["rules.mcp.registered"] = "Registered",
        ["rules.mcp.none"] = "Not registered",
        ["rules.inject.done"] = "[Inver] Completed rule & MCP binding (language: {0}, command: {1}):",
        ["rules.eject.done"] = "[Inver] Completed clean rule & MCP ejection:",
        ["rules.action.updated"] = "Updated/Written",
        ["rules.action.uptodate"] = "Up to date",
        ["rules.action.removed"] = "Removed",
        ["rules.action.absent"] = "Not found",

        // Four-way status evaluation
        ["status.missing_local_repo.summary"] = "Managed Project is not cloned locally yet",
        ["status.missing_local_repo.action_manual"] = "Clone the repository to {0} first",
        ["status.missing_local_repo.action_clone"] = "Run `inver project clone {0}` to clone it to the expected relative path",
        ["status.invalid_repo.default_reason"] = "Directory is not a valid Git repository",
        ["status.invalid_repo.action"] = "Ensure the directory is a Git repository with at least one commit",
        ["status.pending_init.summary"] = "Registered but Context Space is not initialized yet",
        ["status.pending_init.action"] = "Choose Init (inspection + Q&A), Import (existing docs), or Blank (zero-token skeleton)",
        ["status.context_conflict.summary"] = "Context Space has unresolved Git merge conflicts",
        ["status.context_conflict.action"] = "Open conflict resolution to choose ours, theirs, manual merge, or Agent-assisted merge",
        ["status.alert_intercepted.summary"] = "{0} unresolved Sync Alert(s) target this device: {1}",
        ["status.alert_intercepted.action"] = "Push your code or resolve divergence on this device first; alerts will auto-resolve once aligned",
        ["status.missing_anchor.summary"] = "Anchor commit {0} (from {1}) is missing on the Repo Remote; source device likely forgot `git push`",
        ["status.missing_anchor.action"] = "Record a cross-device Sync Alert so the source device is intercepted on return",
        ["status.branch_mismatch.summary"] = "Branch mismatch (local: {0}, anchor: {1})",
        ["status.branch_mismatch.action"] = "Switch local branch to {0} or confirm updating the anchor on the current branch",
        ["status.repo_diverged.summary"] = "Code repository diverged from remote ({0} ahead, {1} behind)",
        ["status.repo_diverged.action"] = "Reconcile via merge/rebase manually or run read-only Agent conflict diagnosis",
        ["status.dirty_conflict.summary"] = "Local code has uncommitted changes while remote updates are pending",
        ["status.dirty_conflict.action"] = "Commit or stash local repository changes before pulling",
        ["status.both_changed.summary"] = "Both local and remote Context Space have unsynced changes",
        ["status.both_changed.action"] = "Run `inver pull` to attempt a three-way merge; resolve conflicts with Agent assistance if needed",
        ["status.need_pull.action"] = "Run `inver pull` to fast-forward code and Context Space safely",
        ["status.aligned.summary"] = "Code repository and Context Space are fully aligned",
        ["status.aligned.action"] = "Ready to continue development",
        ["status.part.repo_behind"] = "code behind remote by {0} commit(s)",
        ["status.part.checkout_worktree"] = "Context Space worktree not checked out locally",
        ["status.part.context_behind"] = "context behind Vault Remote by {0} commit(s)",
        ["status.part.repo_dirty"] = "local code has uncommitted changes",
        ["status.part.repo_ahead"] = "code ahead of remote by {0} unpushed commit(s)",
        ["status.part.context_dirty"] = "local Context Space has uncommitted edits",
        ["status.part.context_ahead"] = "context ahead of Vault Remote by {0} commit(s)",
        ["status.part.anchor_behind"] = "Repo Anchor needs refresh to latest HEAD",
        ["status.push_action.commit"] = "Commit changes in the code repository first, then run `inver push`",
        ["status.push_action.push_code"] = "Run `git push` in the code repository first, then run `inver push`",
        ["status.push_action.local_checkpoint"] = "Run `inver push` to create a local context checkpoint snapshot",
        ["status.push_action.push_context"] = "Run `inver push` to refresh Repo Anchor and push Context Space",

        // Sync engine messages
        ["sync.dirty_blocked"] = "Local code repository has uncommitted changes; context push blocked to prevent drift.",
        ["sync.dirty_hint"] = "Run `git commit` first, or pass `--allow-dirty` in emergencies (marks anchor as dirty).",
        ["sync.unpushed_blocked"] = "Local code is ahead of Repo Remote by {0} unpushed commit(s); context push blocked.",
        ["sync.unpushed_hint"] = "Run `git push` in the code repository first, or pass `--push-repo` to authorize Inver to push code.",
        ["sync.stale_evidence_blocked"] = "{0} Active Evidence file(s) belong to closed phases and have not been cleaned or demoted.",
        ["sync.stale_evidence_hint"] = "Clean or demote stale evidence first, or pass `--ignore-stale-evidence` to override.",
        ["sync.leak_blocked"] = "Secret leak scanner blocked push: found {0} potential plaintext secret(s).",
        ["sync.leak_hint"] = "Remove plaintext secrets from regular docs and store them via `inver secret add`.",
        ["sync.push_uptodate"] = "Context Space is already up to date; nothing to push.",
        ["sync.push_local_ok"] = "Created local context checkpoint snapshot (anchor {0})",
        ["sync.push_remote_ok"] = "Pushed Context Space to Vault Remote (anchor {0})",
        ["sync.push_alerts_resolved_suffix"] = " and auto-resolved {0} Sync Alert(s)",
        ["sync.pull_uptodate"] = "Code and Context Space are already up to date.",
        ["sync.aligned_ok"] = "Code repository and Context Space are fully aligned.",
        ["sync.merged_and_pushed"] = "Completed conflict-free bidirectional context merge and pushed to Vault Remote.",
        ["sync.alert_recorded"] = "Recorded cross-device Sync Alert ({1}) targeting {0}; that device will be intercepted on return.",

        // MCP key messages
        ["mcp.state_line_warning"] = "Warning: {0} currently has {1} lines, exceeding the recommended limit ({2} lines). Keep STATE.md concise and move details into plans/ or notes/.",
        ["mcp.write_leak_blocked"] = "Write blocked: detected potential plaintext secret or known project secret value. Never store secrets in regular context docs.",
        ["mcp.read_secret_blocked"] = "Reading encrypted secrets or local plaintext secret directories via inver_read is forbidden; use inver_secret_list instead.",
        ["mcp.secret_list_note"] = "Returns secret metadata and local isolated paths only. Never copy secret plaintext into chat or regular context documents.",
        ["mcp.phase_close_blocked"] = "Phase {0} still has {1} active evidence file(s); closing the phase silently is forbidden.",
        ["mcp.phase_close_action"] = "Handle every listed file via inver_evidence_demote (move to local scratch/), inver_evidence_clean (delete), or re-register under the next active phase.",
    };
}
