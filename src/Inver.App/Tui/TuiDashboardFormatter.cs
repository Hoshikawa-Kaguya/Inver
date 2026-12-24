using System.Globalization;
using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Inver.Security;

namespace Inver.App.Tui;

/// <summary>
/// 与终端控件解耦的纯文本格式化器：生成 TUI 顶部标题、告警横幅、受管工程徽章行与四方详情视图文本。
/// </summary>
public static class TuiDashboardFormatter
{
    /// <summary>
    /// 构造主窗口标题栏文本，并在存在可用新版本、过时 AI Agent 规则或失效 MCP 路径时附加紧凑徽标。
    /// </summary>
    /// <param name="version">Inver 版本号。</param>
    /// <param name="config">本机配置。</param>
    /// <param name="loc">多语言服务。</param>
    /// <param name="availableUpdateVersion">可选的新可用版本号（不含 <c>v</c>）。</param>
    /// <param name="outdatedRuleCount">已挂载但待升级的 AI Agent 规则数量。</param>
    /// <param name="brokenMcpCount">已注册但命令路径失效的 AI Agent MCP 数量。</param>
    /// <returns>格式化后的标题文本。</returns>
    public static string BuildHeaderTitle(
        string version,
        LocalConfig config,
        ILocalizationService loc,
        string? availableUpdateVersion = null,
        int outdatedRuleCount = 0,
        int brokenMcpCount = 0)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(loc);

        string modeText = config.Mode == VaultMode.Local
            ? loc.GetString("doctor.mode.local")
            : loc.Format("doctor.mode.synced", config.VaultRemote ?? "N/A");

        StringBuilder sb = new(loc.Format("tui.header.title", version, config.DeviceName, modeText, loc.CurrentLanguage));
        if (!string.IsNullOrWhiteSpace(availableUpdateVersion))
        {
            sb.Append(' ');
            sb.Append(loc.Format("tui.header.update_badge", availableUpdateVersion));
        }

        if (outdatedRuleCount > 0)
        {
            sb.Append(' ');
            sb.Append(loc.GetString("tui.header.rules_badge"));
        }

        if (brokenMcpCount > 0)
        {
            sb.Append(' ');
            sb.Append(loc.GetString("tui.header.mcp_broken_badge"));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 根据四方同步健康度返回统一状态徽章。
    /// </summary>
    /// <param name="health">同步健康度。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>状态徽章文本。</returns>
    public static string GetHealthBadge(SyncHealth health, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        return health switch
        {
            SyncHealth.Aligned => "[✓]",
            SyncHealth.NeedPull => "[↓]",
            SyncHealth.NeedPush => "[↑]",
            SyncHealth.PendingInit => "[○]",
            SyncHealth.PendingRelocation => "[→]",
            SyncHealth.MissingLocalRepo => loc.GetString("tui.badge.missing_repo"),
            SyncHealth.ContextConflict or SyncHealth.RepoDiverged or SyncHealth.BothChanged or SyncHealth.DirtyConflict => "[⚡]",
            SyncHealth.AlertIntercepted or SyncHealth.MissingAnchor or SyncHealth.BranchMismatch or SyncHealth.InvalidRepo => "[!]",
            _ => "[?]",
        };
    }

    /// <summary>
    /// 返回「单词 — 文本说明」格式的统一多语言健康状态展示文本。
    /// </summary>
    /// <param name="health">同步健康度。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>含单字标签与说明的健康状态文本。</returns>
    public static string FormatHealthText(SyncHealth health, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);
        return loc.GetString($"health.label.{health}");
    }

    /// <summary>
    /// 构造左侧列表中的单个受管工程行文本。
    /// </summary>
    /// <param name="status">四方状态对象。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>带徽章的行文本。</returns>
    public static string BuildProjectListEntry(FourWayStatus status, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(status);
        string badge = GetHealthBadge(status.Health, loc);
        return $"{badge} {status.Project.RelPath}";
    }

    /// <summary>
    /// 汇总顶部横幅文本，严格遵循「未决跨机同步告警 &gt; 失效 MCP / 新版本 / 规则块待更新 &gt; 默认提示」优先级。
    /// </summary>
    /// <param name="statuses">全部受管工程状态列表。</param>
    /// <param name="loc">多语言服务。</param>
    /// <param name="currentVersion">当前运行的 Inver 版本号（用于无告警时拼装新版本提示）。</param>
    /// <param name="availableUpdateVersion">可选的可用新版本号。</param>
    /// <param name="outdatedRuleCount">已挂载但待升级的 AI Agent 规则数量。</param>
    /// <param name="brokenMcpCount">已注册但命令路径失效的 AI Agent MCP 数量。</param>
    /// <returns>顶部横幅文本与是否存在未决跨机同步告警的标记。</returns>
    public static (string BannerText, bool HasAlerts) BuildAlertBanner(
        IReadOnlyList<FourWayStatus> statuses,
        ILocalizationService loc,
        string? currentVersion = null,
        string? availableUpdateVersion = null,
        int outdatedRuleCount = 0,
        int brokenMcpCount = 0)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(loc);

        int totalAlerts = 0;
        FourWayStatus? firstWithAlert = null;
        SyncAlert? firstAlert = null;

        foreach (FourWayStatus status in statuses)
        {
            if (status.AllUnresolvedAlerts.Count == 0)
            {
                continue;
            }

            totalAlerts += status.AllUnresolvedAlerts.Count;
            if (firstWithAlert is null)
            {
                firstWithAlert = status;
                firstAlert = status.AllUnresolvedAlerts[0];
            }
        }

        if (totalAlerts == 0 || firstWithAlert is null || firstAlert is null)
        {
            bool hasUpdate = !string.IsNullOrWhiteSpace(availableUpdateVersion);
            bool hasBrokenMcp = brokenMcpCount > 0;
            bool hasOutdatedRules = outdatedRuleCount > 0;

            if (hasUpdate && hasBrokenMcp)
            {
                return (loc.Format("tui.banner.update_and_mcp_broken", availableUpdateVersion!, brokenMcpCount), false); // SAFE: hasUpdate 为 true 时版本号非空。
            }

            if (hasBrokenMcp)
            {
                return (loc.Format("tui.banner.mcp_broken_only", brokenMcpCount), false);
            }

            if (hasUpdate && hasOutdatedRules)
            {
                return (loc.Format("tui.banner.update_and_rules", availableUpdateVersion!, outdatedRuleCount), false); // SAFE: hasUpdate 为 true 时版本号非空。
            }

            if (hasUpdate)
            {
                string current = string.IsNullOrWhiteSpace(currentVersion) ? Inver.Core.InverVersion.Current : currentVersion;
                return (loc.Format("tui.banner.update_only", availableUpdateVersion!, current), false); // SAFE: hasUpdate 为 true 时版本号非空。
            }

            if (hasOutdatedRules)
            {
                return (loc.Format("tui.banner.rules_only", outdatedRuleCount), false);
            }

            return (loc.GetString("tui.alert.none"), false);
        }

        RepoAnchor? firstAnchor = firstWithAlert.Context.Manifest?.Anchor;
        string shortSha = firstAnchor is { IsUnborn: true }
            ? loc.GetString("health.unborn_sha")
            : (string.IsNullOrWhiteSpace(firstAnchor?.ShortSha) ? "unknown" : firstAnchor.ShortSha);
        string banner = loc.Format(
            "tui.alert.banner",
            totalAlerts,
            firstWithAlert.Project.RelPath,
            firstAlert.TargetDeviceName,
            shortSha);
        return (banner, true);
    }

    /// <summary>
    /// 构造右侧详情面板展示的受管工程四方完整详情文本。
    /// </summary>
    /// <param name="status">选中工程的四方状态。</param>
    /// <param name="keyStoreStatus">本机密钥托管后端状态。</param>
    /// <param name="secretCount">该工程已登记加密凭据数量。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>多行详情文本。</returns>
    public static string BuildProjectDetailText(
        FourWayStatus status,
        KeyStoreStatus keyStoreStatus,
        int secretCount,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(keyStoreStatus);
        ArgumentNullException.ThrowIfNull(loc);

        StringBuilder sb = new();
        sb.AppendLine(loc.Format("tui.detail.header", status.Project.RelPath, status.Project.Id));
        sb.AppendLine(loc.Format("tui.detail.health", GetHealthBadge(status.Health, loc), FormatHealthText(status.Health, loc)));
        sb.AppendLine(new string('─', 60));

        if (status.Relocation.IsPending)
        {
            string relocationKey = status.Relocation.HasConflict
                ? "tui.detail.relocation_conflict"
                : "tui.detail.relocation_pending";
            sb.AppendLine(loc.Format(relocationKey, status.Relocation.SourceRelPath ?? string.Empty, status.Project.RelPath));
        }

        if (status.LocalRepo.DirectoryExists && status.LocalRepo.IsValidGitRepo)
        {
            int dirtyItemCount = status.LocalRepo.StagedCount
                + status.LocalRepo.UnstagedCount
                + status.LocalRepo.UntrackedCount;
            string repoWorktreeState = status.LocalRepo.IsDirty
                ? (dirtyItemCount > 0
                    ? loc.Format("tui.detail.worktree_modified_count", dirtyItemCount)
                    : loc.GetString("tui.detail.worktree_modified"))
                : loc.GetString("tui.detail.worktree_clean");

            if (status.LocalRepo.IsUnborn)
            {
                sb.AppendLine(loc.Format(
                    "tui.detail.local_repo_unborn",
                    status.LocalRepo.Branch,
                    loc.GetString("health.unborn_sha"),
                    repoWorktreeState));
            }
            else
            {
                sb.AppendLine(loc.Format(
                    "tui.detail.local_repo",
                    status.LocalRepo.Branch,
                    status.LocalRepo.ShortSha,
                    status.LocalRepo.AheadCount,
                    status.LocalRepo.BehindCount,
                    repoWorktreeState));
            }
        }
        else if (status.LocalRepo.DirectoryExists)
        {
            string reason = string.IsNullOrWhiteSpace(status.LocalRepo.InvalidReason)
                ? loc.GetString("status.invalid_repo.default_reason")
                : status.LocalRepo.InvalidReason;
            sb.AppendLine(loc.Format("tui.detail.local_repo_invalid", status.LocalRepoPath, reason));
        }
        else
        {
            sb.AppendLine(loc.Format("tui.detail.local_repo_missing", status.LocalRepoPath));
        }

        RepoAnchor? anchor = status.Context.Manifest?.Anchor;
        if (anchor is not null)
        {
            string anchorSha = anchor.IsUnborn || string.IsNullOrWhiteSpace(anchor.ShortSha)
                ? loc.GetString("health.unborn_sha")
                : anchor.ShortSha;
            sb.AppendLine(loc.Format("tui.detail.anchor", anchor.Branch, anchorSha, anchor.DeviceName));
        }
        else
        {
            sb.AppendLine(loc.GetString("tui.detail.anchor_none"));
        }

        string contextWorktreeState = status.Context.HasLocalChanges
            ? loc.GetString("tui.detail.worktree_modified")
            : loc.GetString("tui.detail.worktree_clean");
        sb.AppendLine(loc.Format(
            "tui.detail.context",
            status.Project.Branch,
            status.Context.AheadCount,
            status.Context.BehindCount,
            contextWorktreeState));

        string resolvedWorktreePath = string.IsNullOrWhiteSpace(status.WorktreePath)
            ? "-"
            : status.WorktreePath;
        if (status.Context.WorktreeExists && !string.IsNullOrWhiteSpace(status.WorktreePath))
        {
            sb.AppendLine(loc.Format("tui.detail.context_path", resolvedWorktreePath));
        }
        else
        {
            sb.AppendLine(loc.Format("tui.detail.context_path_missing", resolvedWorktreePath));
        }

        int totalEvidence = status.Context.Manifest?.Evidence.Count ?? 0;
        sb.AppendLine(loc.Format("tui.detail.evidence", totalEvidence, status.StaleEvidenceCount));

        string keyState = keyStoreStatus.IsAvailable
            ? loc.GetString("doctor.state.ok")
            : loc.GetString("doctor.state.warn");
        sb.AppendLine(loc.Format("tui.detail.secrets", secretCount, keyStoreStatus.BackendName, keyState));

        sb.AppendLine(new string('─', 60));
        sb.AppendLine(loc.Format("tui.detail.summary", status.Summary));
        sb.AppendLine(loc.Format("tui.detail.action", status.RecommendedAction));

        if (status.AllUnresolvedAlerts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(loc.GetString("tui.detail.alerts_header"));
            foreach (SyncAlert alert in status.AllUnresolvedAlerts)
            {
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"  - [{alert.TargetDeviceName}] {alert.Message} ({alert.Id})");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 将多行文本按换行符拆分为可供滚动列表视图渲染的行集合。
    /// </summary>
    /// <param name="text">多行文本。</param>
    /// <returns>逐行列表。</returns>
    public static List<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return [.. text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')];
    }
}
