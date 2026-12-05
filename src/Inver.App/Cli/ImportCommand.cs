using Inver.Agents;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Import;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Git;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 执行 <c>inver import</c>：通用外部文档目录预分类、防泄漏安全快速导入与可选无头 Agent 语义整理。
/// </summary>
public sealed class ImportCommand
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;
    private readonly HeadlessSessionConsole _sessionConsole;
    private readonly AgentWorkflowPromptBuilder _promptBuilder;

    /// <summary>
    /// 初始化 <c>inver import</c> 处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务。</param>
    public ImportCommand(
        GitCommandRunner git,
        RepoInspector repoInspector,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(repoInspector);

        _git = git;
        _repoInspector = repoInspector;
        _loc = localization ?? LocalizationService.Default;
        _sessionConsole = new HeadlessSessionConsole(localization: _loc);
        _promptBuilder = new AgentWorkflowPromptBuilder(_loc);
    }

    /// <summary>
    /// 运行 <c>inver import &lt;target&gt; --from &lt;dir&gt;</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">命令行参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(_loc.GetString("import.usage"));
            return EXIT_USAGE;
        }

        ImportCliOptions options = ParseOptions(args);
        if (string.IsNullOrWhiteSpace(options.Target) || string.IsNullOrWhiteSpace(options.SourceDirectory))
        {
            Console.WriteLine(_loc.GetString("import.usage"));
            return EXIT_USAGE;
        }

        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry? existingProject = registry.FindById(options.Target)
            ?? registry.FindByRelativePath(RelativePathNormalizer.ToRelativePath(config.DevRoot, options.Target));

        IReadOnlyList<LeakExemptionEntry>? existingExemptions = null;
        IReadOnlySet<string>? localSkips = null;
        IReadOnlyList<string>? knownSecrets = null;
        if (existingProject is not null)
        {
            string existingWorktree = vault.Paths.GetProjectWorktreePath(existingProject.Id);
            if (Directory.Exists(existingWorktree))
            {
                ProjectManifest? existingManifest = await ContextSpaceLayout.LoadManifestAsync(existingWorktree, cancellationToken);
                existingExemptions = existingManifest?.LeakExemptions;
                CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);
                ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
                knownSecrets = await secretManager.LoadKnownPlaintextValuesAsync(existingWorktree, cancellationToken);
            }

            LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
            localSkips = await skipStore.GetSkippedImportSourcePathsAsync(existingProject.Id, cancellationToken);
        }

        SecretLeakScanner leakScanner = new();
        ImportPlan plan = await ExternalContextImporter.PreviewAsync(
            options.SourceDirectory,
            config.Limits,
            leakScanner,
            _loc,
            existingExemptions,
            localSkips,
            knownSecrets,
            cancellationToken);

        PrintPreview(plan);

        if (options.DryRun)
        {
            Console.WriteLine(_loc.GetString("import.dry_run_done"));
            return EXIT_OK;
        }

        if (!options.AssumeYes && !Console.IsInputRedirected)
        {
            Console.Write(_loc.Format("import.confirm.prompt", options.Target));
            string answer = (Console.ReadLine() ?? string.Empty).Trim();
            if (string.Equals(answer, "n", StringComparison.OrdinalIgnoreCase)
                || string.Equals(answer, "no", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(_loc.GetString("import.cancelled"));
                return EXIT_OK;
            }
        }

        ManagedProjectEntry project = existingProject
            ?? await vault.RegisterProjectAsync(options.Target, cancellationToken: cancellationToken);

        string worktreePath;
        if (!project.Initialized)
        {
            (worktreePath, _) = await vault.InitializeProjectSpaceAsync(project.Id, cancellationToken: cancellationToken);
        }
        else
        {
            worktreePath = await vault.EnsureProjectWorktreeAsync(project, cancellationToken);
        }

        ImportExecutionOptions execOptions = new()
        {
            ActivePhaseId = options.ActivePhaseId,
            UpdateStateEntry = true,
        };

        ImportExecutionResult importResult;
        await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(
            vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken))
        {
            importResult = await ExternalContextImporter.ExecuteFastImportAsync(
                plan,
                worktreePath,
                config.Limits,
                execOptions,
                cancellationToken);
        }

        Console.WriteLine(_loc.Format(
            "import.done",
            importResult.ImportedTrackedFiles.Count,
            importResult.ImportedScratchFiles.Count,
            importResult.SkippedSecretCandidates.Count));

        if (options.FastMode || importResult.ImportedTrackedFiles.Count == 0)
        {
            return EXIT_OK;
        }

        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(config.DevRoot, project.RelPath);
        string prompt = _promptBuilder.BuildImportReorganizePrompt(project.RelPath, localRepoPath, importResult);

        AgentSessionRequest request = new()
        {
            WorkingDirectory = localRepoPath,
            ProjectId = project.Id,
            Workflow = AgentWorkflowKind.ImportReorganize,
        };

        bool succeeded = await _sessionConsole.RunInteractiveAsync(
            config,
            options.AgentOverride,
            request,
            prompt,
            cancellationToken);

        return succeeded ? EXIT_OK : EXIT_ERROR;
    }

    private void PrintPreview(ImportPlan plan)
    {
        Console.WriteLine(_loc.Format("import.preview.header", plan.SourceDirectory, plan.TotalBytes));
        Console.WriteLine(_loc.Format(
            "import.preview.summary",
            plan.CountByCategory(ImportCategory.StateEntry),
            plan.CountByCategory(ImportCategory.Plan),
            plan.CountByCategory(ImportCategory.Note),
            plan.CountByCategory(ImportCategory.Archive),
            plan.CountByCategory(ImportCategory.Evidence),
            plan.CountByCategory(ImportCategory.Scratch),
            plan.CountByCategory(ImportCategory.SecretCandidate)));

        List<ImportFileItem> secretCandidates =
        [
            .. plan.Items.Where(i => i.Category == ImportCategory.SecretCandidate && !i.IsPreSkippedLocalOnly),
        ];
        int localSkipCount = plan.Items.Count(i => i.Category == ImportCategory.SecretCandidate && i.IsPreSkippedLocalOnly);

        if (secretCandidates.Count > 0)
        {
            Console.WriteLine(_loc.Format("import.preview.secret_warning", secretCandidates.Count));
            foreach (ImportFileItem candidate in secretCandidates)
            {
                Console.WriteLine($"    - {candidate.SourceRelativePath} ({candidate.Reason})");
                foreach (SecretLeakFinding finding in candidate.LeakFindings)
                {
                    Console.WriteLine($"        L{finding.LineNumber} [{finding.RuleName}] -> {finding.MaskedPreview}");
                }
            }
        }

        if (localSkipCount > 0)
        {
            Console.WriteLine(_loc.Format("import.preview.local_skip_summary", localSkipCount));
        }
    }

    private static ImportCliOptions ParseOptions(string[] args)
    {
        ImportCliOptions options = new();
        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--from":
                    options.SourceDirectory = RequireNext(args, ref index, arg);
                    break;
                case "--agent":
                    options.AgentOverride = AgentRunnerRegistry.ParseAlias(RequireNext(args, ref index, arg));
                    break;
                case "--phase":
                    options.ActivePhaseId = RequireNext(args, ref index, arg);
                    break;
                case "--fast":
                    options.FastMode = true;
                    break;
                case "--dry-run":
                    options.DryRun = true;
                    break;
                case "--yes":
                case "-y":
                    options.AssumeYes = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"import 不支持参数: {arg}");
                    }

                    options.Target = arg;
                    break;
            }
        }

        return options;
    }

    private static string RequireNext(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {optionName} 缺少对应值。");
        }

        index++;
        return args[index];
    }

    private sealed class ImportCliOptions
    {
        public string? Target { get; set; }

        public string? SourceDirectory { get; set; }

        public AgentKind? AgentOverride { get; set; }

        public string? ActivePhaseId { get; set; }

        public bool FastMode { get; set; }

        public bool DryRun { get; set; }

        public bool AssumeYes { get; set; }
    }
}
