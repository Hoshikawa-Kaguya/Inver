using Inver.Agents;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 同步相关 CLI 子命令处理器（pull / push / sync / alert / conflict）。
/// </summary>
public sealed class SyncCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化同步命令处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务。</param>
    public SyncCommands(
        GitCommandRunner git,
        RepoInspector repoInspector,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(repoInspector);

        _git = git;
        _repoInspector = repoInspector;
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 执行 <c>inver pull</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunPullAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        bool skipCodePull = !config.Sync.AutoPullCode;
        bool allowBranchMismatch = false;
        RollbackConflictDecision? nonInteractiveConflictPolicy = null;
        string? target = null;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--skip-code":
                    skipCodePull = true;
                    break;
                case "--allow-branch-switch":
                    allowBranchMismatch = true;
                    break;
                case "--on-rollback-conflict":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException($"参数 {arg} 缺少取值（skip|overwrite）。");
                    }

                    index++;
                    nonInteractiveConflictPolicy = ParseRollbackConflictPolicy(args[index]);
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"pull 不支持参数: {arg}");
                    }

                    target = arg;
                    break;
            }
        }

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        if (!vault.IsLocalOnlyMode)
        {
            await vault.FetchVaultAsync(cancellationToken);
        }

        PullOptions options = new()
        {
            SkipCodePull = skipCodePull,
            AllowBranchMismatch = allowBranchMismatch,
            ResolveRelocationRollbackConflictAsync = CreateCliRollbackConflictResolver(nonInteractiveConflictPolicy, _loc),
        };

        if (!string.IsNullOrWhiteSpace(target))
        {
            ManagedProjectEntry resolved = await vault.ResolveRegisteredProjectAsync(target, cancellationToken);
            SyncOperationResult singleResult = await engine.PullProjectAsync(resolved.Id, options, cancellationToken);
            PrintSyncResult(singleResult);
            return singleResult.IsSuccess ? EXIT_OK : EXIT_ERROR;
        }

        IReadOnlyList<FourWayStatus> allStatuses = await vault.InspectAllStatusesAsync(
            fetchVault: false,
            fetchCodeRemotes: false,
            cancellationToken: cancellationToken);
        List<FourWayStatus> batchTargets =
        [
            .. allStatuses.Where(s => s.Project.Initialized || s.Health == SyncHealth.PendingRelocation),
        ];
        if (batchTargets.Count == 0)
        {
            Console.WriteLine("当前无可拉取的受管工程。");
            return EXIT_OK;
        }

        bool anyIssue = false;
        foreach (FourWayStatus item in batchTargets)
        {
            if (item.Health == SyncHealth.MissingLocalRepo)
            {
                PrintSyncResult(new SyncOperationResult
                {
                    Project = item.Project,
                    Outcome = SyncOutcome.Skipped,
                    Health = item.Health,
                    Message = _loc.GetString("sync.batch_skipped_missing"),
                });
                continue;
            }

            SyncOperationResult result = await engine.PullProjectAsync(item.Project.Id, options, cancellationToken);
            PrintSyncResult(result);
            if (!result.IsSuccess)
            {
                anyIssue = true;
            }
        }

        return anyIssue ? EXIT_ERROR : EXIT_OK;
    }

    /// <summary>
    /// 执行 <c>inver push</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunPushAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        PushOptions options = new()
        {
            PushCodeRepo = config.Sync.AssistedRepoPush == AssistedRepoPushPolicy.Auto,
            IgnoreStaleEvidence = config.Sync.StaleEvidence == StaleEvidencePolicy.Ignore,
            AllowBranchSwitch = config.Sync.BranchSwitchPush == BranchSwitchPushPolicy.Auto,
        };
        string? target = null;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--allow-dirty":
                    options.AllowDirty = true;
                    break;
                case "--push-repo":
                    options.PushCodeRepo = true;
                    break;
                case "--ignore-stale-evidence":
                    options.IgnoreStaleEvidence = true;
                    break;
                case "--allow-branch-switch":
                    options.AllowBranchSwitch = true;
                    break;
                case "-m":
                case "--message":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException($"参数 {arg} 缺少提交说明。");
                    }

                    index++;
                    options.CommitMessage = args[index];
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"push 不支持参数: {arg}");
                    }

                    target = arg;
                    break;
            }
        }

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        if (!vault.IsLocalOnlyMode)
        {
            await vault.FetchVaultAsync(cancellationToken);
        }

        IReadOnlyList<string> targets = await ResolveTargetProjectIdsAsync(config, vault, target, cancellationToken);
        if (targets.Count == 0)
        {
            Console.WriteLine("当前无可推送的受管工程。");
            return EXIT_OK;
        }

        bool anyIssue = false;
        foreach (string projectId in targets)
        {
            SyncOperationResult result = await engine.PushProjectAsync(projectId, options, cancellationToken);
            PrintSyncResult(result);
            if (!result.IsSuccess)
            {
                anyIssue = true;
            }
        }

        return anyIssue ? EXIT_ERROR : EXIT_OK;
    }

    /// <summary>
    /// 执行 <c>inver sync</c> 智能双向同步子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunSyncAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        RollbackConflictDecision? nonInteractiveConflictPolicy = null;
        SyncOptions options = new()
        {
            Push = new PushOptions
            {
                PushCodeRepo = config.Sync.AssistedRepoPush == AssistedRepoPushPolicy.Auto,
                IgnoreStaleEvidence = config.Sync.StaleEvidence == StaleEvidencePolicy.Ignore,
                AllowBranchSwitch = config.Sync.BranchSwitchPush == BranchSwitchPushPolicy.Auto,
            },
            Pull = new PullOptions
            {
                SkipCodePull = !config.Sync.AutoPullCode,
            },
        };
        string? target = null;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--allow-dirty":
                    options.Push.AllowDirty = true;
                    break;
                case "--push-repo":
                    options.Push.PushCodeRepo = true;
                    break;
                case "--ignore-stale-evidence":
                    options.Push.IgnoreStaleEvidence = true;
                    break;
                case "--allow-branch-switch":
                    options.Push.AllowBranchSwitch = true;
                    options.Pull.AllowBranchMismatch = true;
                    break;
                case "--skip-code":
                    options.Pull.SkipCodePull = true;
                    break;
                case "--on-rollback-conflict":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException($"参数 {arg} 缺少取值（skip|overwrite）。");
                    }

                    index++;
                    nonInteractiveConflictPolicy = ParseRollbackConflictPolicy(args[index]);
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"sync 不支持参数: {arg}");
                    }

                    target = arg;
                    break;
            }
        }

        options.Pull.ResolveRelocationRollbackConflictAsync = CreateCliRollbackConflictResolver(
            nonInteractiveConflictPolicy,
            _loc);

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        if (!vault.IsLocalOnlyMode)
        {
            await vault.FetchVaultAsync(cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            ManagedProjectEntry resolved = await vault.ResolveRegisteredProjectAsync(target, cancellationToken);
            SyncOperationResult singleResult = await engine.SyncProjectAsync(resolved.Id, options, cancellationToken);
            PrintSyncResult(singleResult);
            return singleResult.IsSuccess ? EXIT_OK : EXIT_ERROR;
        }

        IReadOnlyList<FourWayStatus> allStatuses = await vault.InspectAllStatusesAsync(
            fetchVault: false,
            fetchCodeRemotes: false,
            cancellationToken: cancellationToken);
        List<FourWayStatus> batchTargets =
        [
            .. allStatuses.Where(s => s.Project.Initialized || s.Health == SyncHealth.PendingRelocation),
        ];
        if (batchTargets.Count == 0)
        {
            Console.WriteLine("当前无可同步的受管工程。");
            return EXIT_OK;
        }

        bool anyIssue = false;
        foreach (FourWayStatus item in batchTargets)
        {
            if (item.Health == SyncHealth.MissingLocalRepo)
            {
                PrintSyncResult(new SyncOperationResult
                {
                    Project = item.Project,
                    Outcome = SyncOutcome.Skipped,
                    Health = item.Health,
                    Message = _loc.GetString("sync.batch_skipped_missing"),
                });
                continue;
            }

            SyncOperationResult result = await engine.SyncProjectAsync(item.Project.Id, options, cancellationToken);
            PrintSyncResult(result);
            if (!result.IsSuccess)
            {
                anyIssue = true;
            }
        }

        return anyIssue ? EXIT_ERROR : EXIT_OK;
    }

    /// <summary>
    /// 执行 <c>inver alert</c> 跨机同步告警记账与查看子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAlertAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("用法: inver alert <list|record> [project] [-m <说明>]");
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);

        switch (sub)
        {
            case "list":
            {
                IReadOnlyList<FourWayStatus> statuses = await vault.InspectAllStatusesAsync(fetchRemotes: false, cancellationToken);
                int totalAlerts = 0;
                foreach (FourWayStatus status in statuses)
                {
                    foreach (SyncAlert alert in status.AllUnresolvedAlerts)
                    {
                        totalAlerts++;
                        string tag = string.Equals(alert.TargetDeviceId, config.DeviceId, StringComparison.OrdinalIgnoreCase)
                            ? "[本机待处理]"
                            : $"[指向 {alert.TargetDeviceName}]";
                        Console.WriteLine($"{tag} {status.Project.RelPath} | {alert.Id} | {alert.Message} (来源: {alert.CreatedByDeviceName})");
                    }
                }

                if (totalAlerts == 0)
                {
                    Console.WriteLine("当前无未决的跨机同步告警。");
                }

                return EXIT_OK;
            }
            case "record":
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("用法: inver alert record <project> [-m <说明>]");
                    return EXIT_USAGE;
                }

                string projectTarget = args[1];
                string? note = null;
                for (int index = 2; index < args.Length; index++)
                {
                    if ((args[index] == "-m" || args[index] == "--message") && index + 1 < args.Length)
                    {
                        index++;
                        note = args[index];
                    }
                }

                SyncOperationResult result = await engine.RecordSyncAlertAsync(
                    projectTarget,
                    SyncAlertKind.MissingAnchorCommit,
                    note,
                    cancellationToken);
                PrintSyncResult(result);
                return result.IsSuccess ? EXIT_OK : EXIT_ERROR;
            }
            default:
                Console.Error.WriteLine($"未知 alert 子命令: {sub}");
                return EXIT_USAGE;
        }
    }

    /// <summary>
    /// 执行 <c>inver conflict</c> 上下文冲突查看与解决子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunConflictAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: inver conflict list <project> | inver conflict resolve <project> <file> --ours|--theirs | inver conflict assist <project> [--agent agy|claude|codex]");
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string projectTarget = args[1];
        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);

        switch (sub)
        {
            case "list":
            {
                IReadOnlyList<ContextConflictFile> files = await engine.GetConflictFilesAsync(projectTarget, cancellationToken);
                if (files.Count == 0)
                {
                    Console.WriteLine("当前工程上下文无未解决的合并冲突。");
                    return EXIT_OK;
                }

                Console.WriteLine($"共发现 {files.Count} 个冲突文件:");
                foreach (ContextConflictFile file in files)
                {
                    Console.WriteLine($"  - {file.RelativePath} (base={(file.BaseContent is not null ? "有" : "无")}, ours={(file.OursContent is not null ? "有" : "无")}, theirs={(file.TheirsContent is not null ? "有" : "无")})");
                }

                return EXIT_OK;
            }
            case "resolve":
            {
                if (args.Length < 4)
                {
                    Console.Error.WriteLine("用法: inver conflict resolve <project> <file> --ours|--theirs");
                    return EXIT_USAGE;
                }

                string fileRelPath = args[2];
                ConflictResolutionStrategy strategy = args[3] switch
                {
                    "--ours" => ConflictResolutionStrategy.UseOurs,
                    "--theirs" => ConflictResolutionStrategy.UseTheirs,
                    _ => throw new ArgumentException($"不支持的冲突解决选项: {args[3]}（仅支持 --ours 或 --theirs）"),
                };

                SyncOperationResult result = await engine.ResolveConflictFileAsync(
                    projectTarget,
                    fileRelPath,
                    strategy,
                    cancellationToken: cancellationToken);
                PrintSyncResult(result);
                return result.IsSuccess ? EXIT_OK : EXIT_ERROR;
            }
            case "assist":
            {
                return await RunConflictAssistAsync(config, vault, engine, projectTarget, args[2..], cancellationToken);
            }
            default:
                Console.Error.WriteLine($"未知 conflict 子命令: {sub}");
                return EXIT_USAGE;
        }
    }

    private async Task<int> RunConflictAssistAsync(
        LocalConfig config,
        VaultRepository vault,
        SyncEngine engine,
        string projectTarget,
        string[] extraArgs,
        CancellationToken cancellationToken)
    {
        AgentKind? explicitAgent = null;
        for (int index = 0; index < extraArgs.Length; index++)
        {
            if (extraArgs[index] == "--agent" && index + 1 < extraArgs.Length)
            {
                index++;
                explicitAgent = AgentRunnerRegistry.ParseAlias(extraArgs[index]);
            }
            else
            {
                throw new ArgumentException($"conflict assist 不支持参数: {extraArgs[index]}");
            }
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);
        FourWayStatus status = await vault.InspectFourWayStatusAsync(project, fetchRemotes: false, cancellationToken);
        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(config.DevRoot, project.RelPath);
        HeadlessSessionConsole consoleHost = new(localization: _loc);
        AgentWorkflowPromptBuilder promptBuilder = new(_loc);

        if (status.Health == SyncHealth.ContextConflict)
        {
            IReadOnlyList<ContextConflictFile> conflicts = await engine.GetConflictFilesAsync(project.Id, cancellationToken);
            Console.WriteLine(_loc.Format("agent.conflict.context_start", project.RelPath, conflicts.Count));

            string prompt = promptBuilder.BuildContextConflictMergePrompt(project.RelPath, localRepoPath, conflicts);
            AgentSessionRequest request = new()
            {
                WorkingDirectory = localRepoPath,
                ProjectId = project.Id,
                Workflow = AgentWorkflowKind.ContextConflictMerge,
            };

            bool ok = await consoleHost.RunInteractiveAsync(config, explicitAgent, request, prompt, cancellationToken);
            return ok ? EXIT_OK : EXIT_ERROR;
        }

        if (status.Health is SyncHealth.RepoDiverged or SyncHealth.DirtyConflict or SyncHealth.BranchMismatch)
        {
            Console.WriteLine(_loc.Format("agent.conflict.code_start", project.RelPath, status.Health));
            string gitSnapshot = await _repoInspector.CaptureDivergenceSnapshotAsync(localRepoPath, cancellationToken);
            string prompt = promptBuilder.BuildCodeConflictDiagnosePrompt(
                project.RelPath,
                localRepoPath,
                status.Summary,
                gitSnapshot);

            AgentSessionRequest request = new()
            {
                WorkingDirectory = localRepoPath,
                ProjectId = project.Id,
                Workflow = AgentWorkflowKind.CodeConflictDiagnose,
            };

            bool ok = await consoleHost.RunInteractiveAsync(config, explicitAgent, request, prompt, cancellationToken);
            return ok ? EXIT_OK : EXIT_ERROR;
        }

        Console.WriteLine(_loc.Format("agent.conflict.no_issue", project.RelPath, status.Health));
        return EXIT_OK;
    }

    private async Task<(VaultRepository Vault, SyncEngine Engine)> CreateEngineAsync(
        LocalConfig config,
        CancellationToken cancellationToken)
    {
        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        SecretLeakScanner leakScanner = new();

        SyncEngine engine = new(config, _git, vault, _repoInspector, leakScanner, secretHook, _loc);
        return (vault, engine);
    }

    private static async Task<IReadOnlyList<string>> ResolveTargetProjectIdsAsync(
        LocalConfig config,
        VaultRepository vault,
        string? explicitTarget,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitTarget))
        {
            ManagedProjectEntry resolved = await vault.ResolveRegisteredProjectAsync(explicitTarget, cancellationToken);
            return [resolved.Id];
        }

        VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
        HashSet<string>? enabledFilter = config.EnabledProjects.Count > 0
            ? new HashSet<string>(config.EnabledProjects, StringComparer.OrdinalIgnoreCase)
            : null;

        return
        [
            .. registry.Projects
                .Where(entry => !entry.Archived && entry.Initialized)
                .Where(entry => enabledFilter is null || enabledFilter.Contains(entry.Id))
                .OrderBy(entry => entry.RelPath, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Id),
        ];
    }

    internal static RollbackConflictDecision ParseRollbackConflictPolicy(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "skip" => RollbackConflictDecision.SkipAll,
            "overwrite" => RollbackConflictDecision.OverwriteAll,
            _ => throw new ArgumentException($"无效的 --on-rollback-conflict 取值: {value}（仅支持 skip 或 overwrite）"),
        };
    }

    internal static Func<RollbackConflictContext, CancellationToken, ValueTask<RollbackConflictDecision>>
        CreateCliRollbackConflictResolver(RollbackConflictDecision? explicitPolicy, ILocalizationService loc)
    {
        return (context, _) =>
        {
            if (explicitPolicy is not null)
            {
                return ValueTask.FromResult(explicitPolicy.Value);
            }

            if (Console.IsInputRedirected)
            {
                return ValueTask.FromResult(RollbackConflictDecision.Skip);
            }

            Console.Write(loc.Format(
                "relocate.cli.rollback_conflict_prompt",
                context.RelativePath,
                context.ExistingSourceSizeBytes,
                context.MovedFileSizeBytes));
            string answer = (Console.ReadLine() ?? string.Empty).Trim().ToLowerInvariant();
            RollbackConflictDecision decision = answer switch
            {
                "o" or "overwrite" => RollbackConflictDecision.Overwrite,
                "a" or "all" or "overwrite-all" => RollbackConflictDecision.OverwriteAll,
                "k" or "skip-all" => RollbackConflictDecision.SkipAll,
                _ => RollbackConflictDecision.Skip,
            };
            return ValueTask.FromResult(decision);
        };
    }

    private static void PrintSyncResult(SyncOperationResult result)
    {
        string badge = result.Outcome switch
        {
            SyncOutcome.UpToDate or SyncOutcome.Pulled or SyncOutcome.Pushed or SyncOutcome.Merged => "[✓]",
            SyncOutcome.Relocated => "[→]",
            SyncOutcome.Skipped => "[跳过]",
            SyncOutcome.AlertRecorded => "[!]",
            SyncOutcome.Conflict => "[⚡]",
            SyncOutcome.Blocked => "[阻断]",
            SyncOutcome.Failed => "[失败]",
            _ => "[?]",
        };

        Console.WriteLine($"{badge} {result.Project.RelPath} ({result.Outcome}) — {result.Message}");

        if (!string.IsNullOrWhiteSpace(result.NextStepHint))
        {
            Console.WriteLine($"    建议: {result.NextStepHint}");
        }

        foreach (SecretLeakFinding leak in result.LeakFindings)
        {
            Console.WriteLine($"    [泄漏拦截] {leak.RelativePath}:{leak.LineNumber} ({leak.RuleName}) -> {leak.MaskedPreview}");
        }

        foreach (ContextConflictFile conflict in result.ConflictFiles)
        {
            Console.WriteLine($"    [冲突文件] {conflict.RelativePath}");
        }
    }
}
