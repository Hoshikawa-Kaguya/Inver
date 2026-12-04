using System.Globalization;
using Inver.Core.Domain;
using Inver.Core.Inspection;
using Inver.Core.Sync;

namespace Inver.Git;

/// <summary>
/// 探测受管工程本机代码仓库及其上游代码远端的只读 Git 状态，并提供受控克隆能力。
/// </summary>
public sealed class RepoInspector
{
    private const string DETACHED_BRANCH_LABEL = "(detached)";
    private const char FIELD_SEPARATOR = '\x1F';
    private const int LOG_FIELD_COUNT = 4;

    private readonly GitCommandRunner _git;

    /// <summary>
    /// 使用指定 Git 命令执行器初始化代码仓库探测器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    public RepoInspector(GitCommandRunner git)
    {
        ArgumentNullException.ThrowIfNull(git);
        _git = git;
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
                InvalidReason = "本机工程目录不存在",
            };
        }

        string gitMarker = Path.Combine(repoPath, ".git");
        if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker))
        {
            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                InvalidReason = "目录不是 Git 仓库（缺少 .git）",
            };
        }

        if (fetchRemote)
        {
            // 拉取失败不中断本地状态探测，例如离线或无 origin 时仍可返回本地现状。
            _ = await FetchAsync(repoPath, cancellationToken);
        }

        GitCommandResult logResult = await _git.RunAsync(
            ["-C", repoPath, "log", "-1", "--format=%H%x1f%h%x1f%ct%x1f%s", "HEAD"],
            cancellationToken: cancellationToken);

        if (!logResult.IsSuccess || string.IsNullOrWhiteSpace(logResult.StandardOutput))
        {
            return new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                InvalidReason = "无法读取 Git HEAD（可能尚无提交或仓库异常）",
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
                InvalidReason = "解析 Git HEAD 提交信息失败",
            };
        }

        GitCommandResult branchResult = await _git.RunAsync(
            ["-C", repoPath, "symbolic-ref", "--short", "-q", "HEAD"],
            cancellationToken: cancellationToken);

        bool isDetached = !branchResult.IsSuccess || string.IsNullOrWhiteSpace(branchResult.StandardOutput);
        string branchName = isDetached ? DETACHED_BRANCH_LABEL : branchResult.StandardOutput.Trim();

        GitCommandResult originResult = await _git.RunAsync(
            ["-C", repoPath, "remote", "get-url", "origin"],
            cancellationToken: cancellationToken);
        string? originUrl = originResult.IsSuccess && !string.IsNullOrWhiteSpace(originResult.StandardOutput)
            ? originResult.StandardOutput.Trim()
            : null;

        (int staged, int unstaged, int untracked) = await InspectWorkingTreeAsync(repoPath, cancellationToken);
        (bool hasUpstream, string? upstreamRef, int ahead, int behind) = await InspectUpstreamAsync(repoPath, cancellationToken);

        bool? anchorExistsLocally = null;
        bool? anchorExistsInRemote = null;

        if (!string.IsNullOrWhiteSpace(anchorCommitSha))
        {
            anchorExistsLocally = await CommitExistsLocallyAsync(repoPath, anchorCommitSha, cancellationToken);
            if (hasUpstream || originUrl is not null)
            {
                anchorExistsInRemote = await CommitExistsInAnyRemoteTrackingBranchAsync(
                    repoPath,
                    anchorCommitSha,
                    cancellationToken);
            }
        }

        return new RepoGitState
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            Branch = branchName,
            IsDetached = isDetached,
            HeadSha = logParts[0],
            ShortSha = logParts[1],
            HeadCommitTimeUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            HeadSubject = logParts[3],
            OriginUrl = originUrl,
            HasUpstream = hasUpstream,
            UpstreamRef = upstreamRef,
            AheadCount = ahead,
            BehindCount = behind,
            StagedCount = staged,
            UnstagedCount = unstaged,
            UntrackedCount = untracked,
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

        return new RepoAnchor
        {
            Branch = repoState.Branch,
            IsDetached = repoState.IsDetached,
            CommitSha = repoState.HeadSha,
            ShortSha = repoState.ShortSha,
            CommitTimeUtc = repoState.HeadCommitTimeUtc ?? DateTimeOffset.UtcNow,
            DeviceId = deviceId,
            DeviceName = deviceName,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Dirty = allowDirty && repoState.IsDirty,
        };
    }

    private async Task<(int Staged, int Unstaged, int Untracked)> InspectWorkingTreeAsync(
        string repoPath,
        CancellationToken cancellationToken)
    {
        GitCommandResult statusResult = await _git.RunAsync(
            ["-C", repoPath, "status", "--porcelain=v1"],
            cancellationToken: cancellationToken);

        if (!statusResult.IsSuccess || string.IsNullOrEmpty(statusResult.StandardOutput))
        {
            return (0, 0, 0);
        }

        int staged = 0;
        int unstaged = 0;
        int untracked = 0;

        string[] lines = statusResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length < 2)
            {
                continue;
            }

            if (line[0] == '?' && line[1] == '?')
            {
                untracked++;
                continue;
            }

            if (line[0] != ' ')
            {
                staged++;
            }

            if (line[1] != ' ')
            {
                unstaged++;
            }
        }

        return (staged, unstaged, untracked);
    }

    private async Task<(bool HasUpstream, string? UpstreamRef, int Ahead, int Behind)> InspectUpstreamAsync(
        string repoPath,
        CancellationToken cancellationToken)
    {
        GitCommandResult upstreamResult = await _git.RunAsync(
            ["-C", repoPath, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"],
            cancellationToken: cancellationToken);

        if (!upstreamResult.IsSuccess || string.IsNullOrWhiteSpace(upstreamResult.StandardOutput))
        {
            return (false, null, 0, 0);
        }

        string upstreamRef = upstreamResult.StandardOutput.Trim();
        GitCommandResult countResult = await _git.RunAsync(
            ["-C", repoPath, "rev-list", "--left-right", "--count", $"HEAD...{upstreamRef}"],
            cancellationToken: cancellationToken);

        if (!countResult.IsSuccess || string.IsNullOrWhiteSpace(countResult.StandardOutput))
        {
            return (true, upstreamRef, 0, 0);
        }

        string[] tokens = countResult.StandardOutput.Trim().Split(
            ['\t', ' '],
            StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length >= 2
            && int.TryParse(tokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ahead)
            && int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int behind))
        {
            return (true, upstreamRef, ahead, behind);
        }

        return (true, upstreamRef, 0, 0);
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
