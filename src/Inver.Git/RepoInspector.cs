using System.Globalization;
using Inver.Core.Domain;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Sync;

namespace Inver.Git;

/// <summary>
/// 探测受管工程本机代码仓库及其上游代码远端的只读 Git 状态，并提供受控克隆能力。
/// </summary>
public sealed class RepoInspector
{
    private const string DETACHED_BRANCH_LABEL = "(detached)";
    private const string INITIAL_OID_LABEL = "(initial)";
    private const char FIELD_SEPARATOR = '\x1F';
    private const int LOG_FIELD_COUNT = 4;

    private readonly GitCommandRunner _git;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 使用指定 Git 命令执行器初始化代码仓库探测器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    public RepoInspector(GitCommandRunner git, ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        _git = git;
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 对指定代码仓库执行只读 <c>git fetch --prune</c>，同步上游代码远端跟踪引用。
    /// </summary>
    /// <param name="repoPath">本机代码仓库绝对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Git 执行结果。</returns>
    public Task<GitCommandResult> FetchAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        return _git.RunAsync(
            ["-C", repoPath, "fetch", "--all", "--prune"],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// 将指定远端地址克隆至目标本机路径（用于新设备一键补克隆缺失的受管工程）。
    /// </summary>
    /// <param name="repoUrl">代码远端 Git URL。</param>
    /// <param name="targetRepoPath">目标本机绝对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Git 执行结果。</returns>
    public Task<GitCommandResult> CloneAsync(
        string repoUrl,
        string targetRepoPath,
        CancellationToken cancellationToken = default)
    {
        string? parentDir = Path.GetDirectoryName(targetRepoPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        return _git.RunAsync(
            ["clone", repoUrl, targetRepoPath],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// 采集代码仓库完整只读状态，并按需校验上下文锚点提交在本机与代码远端的可达性。
    /// </summary>
    /// <param name="repoPath">本机代码仓库绝对路径。</param>
    /// <param name="anchorCommitSha">可选的上下文代码锚点完整 SHA。</param>
    /// <param name="fetchRemote">是否在探测前先执行只读 <c>git fetch</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本机与上游代码仓库状态快照。</returns>
    public async Task<RepoGitState> InspectAsync(
        string repoPath,
        string? anchorCommitSha = null,
        bool fetchRemote = false,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(repoPath))
        {
            return new RepoGitState
            {
                DirectoryExists = false,
                IsValidGitRepo = false,
                InvalidReason = _loc.GetString("repo.invalid.missing_dir"),
            };
        }

        string gitMarker = Path.Combine(repoPath, ".git");
        if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker))
        {
            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                InvalidReason = _loc.GetString("repo.invalid.not_git"),
            };
        }

        if (fetchRemote)
        {
            // 拉取失败不中断本地状态探测，例如离线或无 origin 时仍可返回本地现状。
            _ = await FetchAsync(repoPath, cancellationToken);
        }

        // 先采集 origin 与 porcelain v2 状态，确保零提交仓库（Unborn HEAD）同样能获取分支名、脏文件计数与 origin URL。
        GitCommandResult originResult = await _git.RunAsync(
            ["-C", repoPath, "remote", "get-url", "origin"],
            cancellationToken: cancellationToken);
        string? originUrl = originResult.IsSuccess && !string.IsNullOrWhiteSpace(originResult.StandardOutput)
            ? originResult.StandardOutput.Trim()
            : null;

        PorcelainV2Snapshot statusSnap = await InspectPorcelainV2StatusAsync(repoPath, cancellationToken);
        if (!statusSnap.Succeeded)
        {
            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                OriginUrl = originUrl,
                InvalidReason = _loc.GetString("repo.invalid.unreadable_repo"),
            };
        }

        GitCommandResult logResult = await _git.RunAsync(
            ["-C", repoPath, "log", "-1", "--format=%H%x1f%h%x1f%ct%x1f%s", "HEAD"],
            cancellationToken: cancellationToken);

        if (!logResult.IsSuccess || string.IsNullOrWhiteSpace(logResult.StandardOutput))
        {
            string? symbolicBranch = await TryReadSymbolicHeadBranchAsync(repoPath, cancellationToken);
            bool isUnbornRepo = statusSnap.IsUnborn || !string.IsNullOrWhiteSpace(symbolicBranch);
            if (!isUnbornRepo)
            {
                return new RepoGitState
                {
                    DirectoryExists = true,
                    IsValidGitRepo = false,
                    OriginUrl = originUrl,
                    InvalidReason = _loc.GetString("repo.invalid.unreadable_head"),
                };
            }

            string unbornBranch = !string.IsNullOrWhiteSpace(statusSnap.Branch)
                && !string.Equals(statusSnap.Branch, DETACHED_BRANCH_LABEL, StringComparison.Ordinal)
                ? statusSnap.Branch
                : (symbolicBranch ?? "main");

            bool? unbornAnchorLocal = string.IsNullOrWhiteSpace(anchorCommitSha) ? null : false;
            bool? unbornAnchorRemote = null;
            if (!string.IsNullOrWhiteSpace(anchorCommitSha) && originUrl is not null)
            {
                unbornAnchorRemote = await CommitExistsInAnyRemoteTrackingBranchAsync(
                    repoPath,
                    anchorCommitSha,
                    cancellationToken);
            }

            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = true,
                IsUnborn = true,
                Branch = unbornBranch,
                IsDetached = false,
                HeadSha = string.Empty,
                ShortSha = string.Empty,
                HeadCommitTimeUtc = null,
                HeadSubject = string.Empty,
                OriginUrl = originUrl,
                HasUpstream = false,
                UpstreamRef = null,
                AheadCount = 0,
                BehindCount = 0,
                HasUnpushedHeadWithoutUpstream = false,
                StagedCount = statusSnap.StagedCount,
                UnstagedCount = statusSnap.UnstagedCount,
                UntrackedCount = statusSnap.UntrackedCount,
                AnchorExistsLocally = unbornAnchorLocal,
                AnchorExistsInRemote = unbornAnchorRemote,
            };
        }

        string[] logParts = logResult.StandardOutput.Trim().Split(FIELD_SEPARATOR, LOG_FIELD_COUNT);
        if (logParts.Length < LOG_FIELD_COUNT
            || !long.TryParse(logParts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSeconds))
        {
            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                OriginUrl = originUrl,
                InvalidReason = _loc.GetString("repo.invalid.parse_head_failed"),
            };
        }

        string headSha = logParts[0];
        bool? anchorExistsLocally = null;
        bool? anchorExistsInRemote = null;
        bool upstreamTracksDifferentBranch = !statusSnap.IsDetached
            && statusSnap.HasUpstream
            && !IsSameNameUpstream(statusSnap.Branch, statusSnap.UpstreamRef);
        bool hasSameBranchUpstream = statusSnap.HasUpstream && !upstreamTracksDifferentBranch;
        bool hasUnpushedHeadWithoutUpstream = false;

        if (!hasSameBranchUpstream && !string.IsNullOrWhiteSpace(originUrl))
        {
            bool headExistsInRemote = await CommitExistsInAnyRemoteTrackingBranchAsync(repoPath, headSha, cancellationToken);
            hasUnpushedHeadWithoutUpstream = !headExistsInRemote;
        }

        if (!string.IsNullOrWhiteSpace(anchorCommitSha))
        {
            bool anchorIsHead = string.Equals(anchorCommitSha, headSha, StringComparison.OrdinalIgnoreCase);
            anchorExistsLocally = anchorIsHead
                ? true
                : await CommitExistsLocallyAsync(repoPath, anchorCommitSha, cancellationToken);

            if (statusSnap.HasUpstream || originUrl is not null)
            {
                anchorExistsInRemote = anchorIsHead && hasSameBranchUpstream && statusSnap.AheadCount == 0
                    ? true
                    : (anchorIsHead && !hasSameBranchUpstream
                        ? !hasUnpushedHeadWithoutUpstream
                        : await CommitExistsInAnyRemoteTrackingBranchAsync(repoPath, anchorCommitSha, cancellationToken));
            }
        }

        return new RepoGitState
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            IsUnborn = false,
            Branch = statusSnap.Branch,
            IsDetached = statusSnap.IsDetached,
            HeadSha = headSha,
            ShortSha = logParts[1],
            HeadCommitTimeUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            HeadSubject = logParts[3],
            OriginUrl = originUrl,
            HasUpstream = hasSameBranchUpstream,
            UpstreamRef = statusSnap.UpstreamRef,
            UpstreamTracksDifferentBranch = upstreamTracksDifferentBranch,
            AheadCount = hasSameBranchUpstream ? statusSnap.AheadCount : 0,
            BehindCount = hasSameBranchUpstream ? statusSnap.BehindCount : 0,
            HasUnpushedHeadWithoutUpstream = hasUnpushedHeadWithoutUpstream,
            StagedCount = statusSnap.StagedCount,
            UnstagedCount = statusSnap.UnstagedCount,
            UntrackedCount = statusSnap.UntrackedCount,
            AnchorExistsLocally = anchorExistsLocally,
            AnchorExistsInRemote = anchorExistsInRemote,
        };
    }

    /// <summary>
    /// 采集本地 Git 仓库的只读历史统计线索（总提交数、近 30 天频率与近期提交摘要），用于零 Token 静态体检与轻量初始化。
    /// </summary>
    /// <param name="repoPath">本机代码仓库绝对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Git 历史指标对象。</returns>
    public async Task<GitHistoryMetrics> InspectHistoryMetricsAsync(
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        GitHistoryMetrics metrics = new();
        if (!Directory.Exists(repoPath))
        {
            return metrics;
        }

        GitCommandResult totalResult = await _git.RunAsync(
            ["-C", repoPath, "rev-list", "--count", "HEAD"],
            cancellationToken: cancellationToken);
        if (totalResult.IsSuccess
            && int.TryParse(totalResult.StandardOutput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int total))
        {
            metrics.TotalCommitCount = total;
        }

        GitCommandResult recent30Result = await _git.RunAsync(
            ["-C", repoPath, "rev-list", "--count", "--since=30 days ago", "HEAD"],
            cancellationToken: cancellationToken);
        if (recent30Result.IsSuccess
            && int.TryParse(recent30Result.StandardOutput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int recent30))
        {
            metrics.Recent30DayCommitCount = recent30;
        }

        GitCommandResult logResult = await _git.RunAsync(
            ["-C", repoPath, "log", "-n", "30", "--format=%h%x1f%s"],
            cancellationToken: cancellationToken);
        if (logResult.IsSuccess && !string.IsNullOrWhiteSpace(logResult.StandardOutput))
        {
            int subjectLenSum = 0;
            int subjectCount = 0;
            foreach (string rawLine in logResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.TrimEnd('\r');
                int sep = line.IndexOf(FIELD_SEPARATOR);
                if (sep <= 0 || sep + 1 >= line.Length)
                {
                    continue;
                }

                string shortSha = line[..sep];
                string subject = line[(sep + 1)..].Trim();
                metrics.RecentCommitSummaries.Add($"{shortSha} {subject}");
                subjectLenSum += subject.Length;
                subjectCount++;
            }

            if (subjectCount > 0)
            {
                metrics.AverageRecentCommitMessageLength = Math.Round((double)subjectLenSum / subjectCount, 1);
            }
        }

        return metrics;
    }

    /// <summary>
    /// 采集代码仓库分叉或脏冲突的只读诊断摘要（分支状态与左右分叉提交列表），供无头 Agent 只读分析风险与手工解决建议。
    /// </summary>
    /// <param name="repoPath">本机代码仓库绝对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>只读诊断文本快照。</returns>
    public async Task<string> CaptureDivergenceSnapshotAsync(
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        GitCommandResult statusResult = await _git.RunAsync(
            ["-C", repoPath, "status", "--short", "--branch"],
            cancellationToken: cancellationToken);

        GitCommandResult logResult = await _git.RunAsync(
            ["-C", repoPath, "log", "--left-right", "--oneline", "-n", "20", "HEAD...@{u}"],
            cancellationToken: cancellationToken);

        string statusText = statusResult.IsSuccess ? statusResult.StandardOutput.Trim() : "(git status unavailable)";
        string logText = logResult.IsSuccess && !string.IsNullOrWhiteSpace(logResult.StandardOutput)
            ? logResult.StandardOutput.Trim()
            : "(no upstream divergence log)";

        return $"[git status --short --branch]\n{statusText}\n\n[git log --left-right --oneline HEAD...@{{u}}]\n{logText}";
    }

    /// <summary>
    /// 基于已采集的本机代码仓状态构造最新的 <see cref="RepoAnchor"/> 快照。
    /// </summary>
    /// <param name="repoState">有效的本机代码仓状态。</param>
    /// <param name="deviceId">当前设备 ID。</param>
    /// <param name="deviceName">当前设备名。</param>
    /// <param name="allowDirty">是否处于允许脏工作区推送状态。</param>
    /// <returns>新的代码锚点对象。</returns>
    public static RepoAnchor BuildAnchor(
        RepoGitState repoState,
        string deviceId,
        string deviceName,
        bool allowDirty = false)
    {
        ArgumentNullException.ThrowIfNull(repoState);
        if (!repoState.IsValidGitRepo)
        {
            throw new InvalidOperationException($"无法为无效 Git 仓库构建代码锚点: {repoState.InvalidReason}");
        }

        if (repoState.IsUnborn)
        {
            return new RepoAnchor
            {
                Branch = repoState.Branch,
                IsDetached = false,
                IsUnborn = true,
                CommitSha = string.Empty,
                ShortSha = string.Empty,
                CommitTimeUtc = null,
                DeviceId = deviceId,
                DeviceName = deviceName,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                Dirty = repoState.IsDirty,
            };
        }

        return new RepoAnchor
        {
            Branch = repoState.Branch,
            IsDetached = repoState.IsDetached,
            IsUnborn = false,
            CommitSha = repoState.HeadSha,
            ShortSha = repoState.ShortSha,
            CommitTimeUtc = repoState.HeadCommitTimeUtc ?? DateTimeOffset.UtcNow,
            DeviceId = deviceId,
            DeviceName = deviceName,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Dirty = allowDirty && repoState.IsDirty,
        };
    }

    /// <summary>
    /// 校验代码远端指定跟踪分支（<c>refs/remotes/origin/&lt;branch&gt;</c>）是否存在且包含目标提交，用于零提交空仓首次安全对齐。
    /// </summary>
    /// <param name="repoPath">本机代码仓库绝对路径。</param>
    /// <param name="branchName">目标分支名。</param>
    /// <param name="commitSha">预期包含的提交 SHA。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若远端跟踪分支存在且包含该提交则返回 <c>true</c>。</returns>
    public async Task<bool> RemoteBranchContainsCommitAsync(
        string repoPath,
        string branchName,
        string commitSha,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName) || string.IsNullOrWhiteSpace(commitSha))
        {
            return false;
        }

        string remoteRef = $"refs/remotes/origin/{branchName.Trim()}";
        GitCommandResult verifyRef = await _git.RunAsync(
            ["-C", repoPath, "show-ref", "--verify", "--quiet", remoteRef],
            cancellationToken: cancellationToken);
        if (!verifyRef.IsSuccess)
        {
            return false;
        }

        GitCommandResult ancestorCheck = await _git.RunAsync(
            ["-C", repoPath, "merge-base", "--is-ancestor", commitSha.Trim(), remoteRef],
            cancellationToken: cancellationToken);
        return ancestorCheck.IsSuccess;
    }

    /// <summary>
    /// 判定上游跟踪引用（如 <c>origin/main</c> 或 <c>origin/feat/foo</c>）指向的远端分支名是否与本地分支一致。
    /// </summary>
    internal static bool IsSameNameUpstream(string localBranch, string? upstreamRef)
    {
        if (string.IsNullOrWhiteSpace(localBranch) || string.IsNullOrWhiteSpace(upstreamRef))
        {
            return false;
        }

        int slashIndex = upstreamRef.IndexOf('/');
        if (slashIndex <= 0 || slashIndex + 1 >= upstreamRef.Length)
        {
            return false;
        }

        return upstreamRef.AsSpan(slashIndex + 1).Equals(localBranch.AsSpan(), StringComparison.Ordinal);
    }

    private async Task<PorcelainV2Snapshot> InspectPorcelainV2StatusAsync(
        string repoPath,
        CancellationToken cancellationToken)
    {
        GitCommandResult statusResult = await _git.RunAsync(
            ["-C", repoPath, "status", "--porcelain=v2", "--branch"],
            cancellationToken: cancellationToken);

        PorcelainV2Snapshot snap = new()
        {
            Succeeded = statusResult.IsSuccess,
        };
        if (!statusResult.IsSuccess || string.IsNullOrEmpty(statusResult.StandardOutput))
        {
            return snap;
        }

        string[] lines = statusResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length < 2)
            {
                continue;
            }

            if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                string oidVal = line["# branch.oid ".Length..].Trim();
                snap.IsUnborn = string.Equals(oidVal, INITIAL_OID_LABEL, StringComparison.Ordinal);
            }
            else if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                string headVal = line["# branch.head ".Length..].Trim();
                snap.IsDetached = string.Equals(headVal, DETACHED_BRANCH_LABEL, StringComparison.Ordinal);
                snap.Branch = headVal;
            }
            else if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                snap.UpstreamRef = line["# branch.upstream ".Length..].Trim();
                snap.HasUpstream = !string.IsNullOrWhiteSpace(snap.UpstreamRef);
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                string[] abParts = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (abParts.Length >= 2)
                {
                    if (int.TryParse(abParts[0].TrimStart('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ahead))
                    {
                        snap.AheadCount = ahead;
                    }

                    if (int.TryParse(abParts[1].TrimStart('-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int behind))
                    {
                        snap.BehindCount = behind;
                    }
                }
            }
            else if (line[0] == '?')
            {
                snap.UntrackedCount++;
            }
            else if ((line[0] == '1' || line[0] == '2') && line.Length >= 4)
            {
                if (line[2] != '.')
                {
                    snap.StagedCount++;
                }

                if (line[3] != '.')
                {
                    snap.UnstagedCount++;
                }
            }
            else if (line[0] == 'u')
            {
                snap.StagedCount++;
                snap.UnstagedCount++;
            }
        }

        return snap;
    }

    private sealed class PorcelainV2Snapshot
    {
        public bool Succeeded { get; set; }

        public bool IsUnborn { get; set; }

        public string Branch { get; set; } = DETACHED_BRANCH_LABEL;

        public bool IsDetached { get; set; } = true;

        public bool HasUpstream { get; set; }

        public string? UpstreamRef { get; set; }

        public int AheadCount { get; set; }

        public int BehindCount { get; set; }

        public int StagedCount { get; set; }

        public int UnstagedCount { get; set; }

        public int UntrackedCount { get; set; }
    }

    private async Task<string?> TryReadSymbolicHeadBranchAsync(
        string repoPath,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await _git.RunAsync(
            ["-C", repoPath, "symbolic-ref", "--short", "HEAD"],
            cancellationToken: cancellationToken);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardOutput.Trim()
            : null;
    }

    private async Task<bool> CommitExistsLocallyAsync(
        string repoPath,
        string commitSha,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await _git.RunAsync(
            ["-C", repoPath, "cat-file", "-e", $"{commitSha}^{{commit}}"],
            cancellationToken: cancellationToken);
        return result.IsSuccess;
    }

    private async Task<bool> CommitExistsInAnyRemoteTrackingBranchAsync(
        string repoPath,
        string commitSha,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await _git.RunAsync(
            ["-C", repoPath, "branch", "-r", "--contains", commitSha],
            cancellationToken: cancellationToken);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.StandardOutput);
    }
}
