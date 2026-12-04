using Inver.Agents;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Git;

namespace Inver.App.Cli;

/// <summary>
/// 执行 <c>inver init</c>：零 Token 静态体检、三级风险预警与降级抉择，并拉起托管无头 Agent 问答初始化工程上下文。
/// </summary>
public sealed class InitCommand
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
    /// 初始化 <c>inver init</c> 处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务。</param>
    public InitCommand(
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
    /// 运行 <c>inver init &lt;target&gt;</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">命令行参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(_loc.GetString("inspect.usage"));
            return EXIT_USAGE;
        }

        InitCliOptions options = ParseOptions(args);
        if (string.IsNullOrWhiteSpace(options.Target))
        {
            Console.WriteLine(_loc.GetString("inspect.usage"));
            return EXIT_USAGE;
        }

        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        ManagedProjectEntry project = await ResolveOrRegisterProjectAsync(config, vault, options.Target, cancellationToken);
        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(config.DevRoot, project.RelPath);

        GitHistoryMetrics history = await _repoInspector.InspectHistoryMetricsAsync(localRepoPath, cancellationToken);
        CodebaseInspectionReport report = CodebaseInspector.Inspect(
            localRepoPath,
            config.Limits,
            history,
            _loc,
            cancellationToken);

        PrintInspectionCard(project, report);

        if (options.InspectOnly)
        {
            return EXIT_OK;
        }

        InitMode? selectedMode = DecideInitMode(report, options);
        if (selectedMode is null)
        {
            Console.WriteLine(_loc.GetString("inspect.high_risk.cancelled"));
            return EXIT_OK;
        }

        // 确保目标工程已存在隔离孤儿分支与标准上下文骨架，供 MCP 工具直接写入。
        if (!project.Initialized)
        {
            _ = await vault.InitializeProjectSpaceAsync(project.Id, cancellationToken: cancellationToken);
        }

        if (selectedMode == InitMode.Blank)
        {
            Console.WriteLine(_loc.Format("inspect.init_done", project.RelPath));
            return EXIT_OK;
        }

        AgentWorkflowKind workflow = selectedMode == InitMode.Lightweight
            ? AgentWorkflowKind.InitLightweight
            : AgentWorkflowKind.InitFull;

        string prompt = workflow == AgentWorkflowKind.InitLightweight
            ? _promptBuilder.BuildInitLightweightPrompt(project.RelPath, localRepoPath, report)
            : _promptBuilder.BuildInitFullPrompt(project.RelPath, localRepoPath, report);

        AgentSessionRequest request = new()
        {
            WorkingDirectory = localRepoPath,
            ProjectId = project.Id,
            Workflow = workflow,
        };

        bool succeeded = await _sessionConsole.RunInteractiveAsync(
            config,
            options.AgentOverride,
            request,
            prompt,
            cancellationToken);

        if (succeeded)
        {
            Console.WriteLine(_loc.Format("inspect.init_done", project.RelPath));
        }

        return succeeded ? EXIT_OK : EXIT_ERROR;
    }

    private static async Task<ManagedProjectEntry> ResolveOrRegisterProjectAsync(
        LocalConfig config,
        VaultRepository vault,
        string target,
        CancellationToken cancellationToken)
    {
        VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry? existing = registry.FindById(target)
            ?? registry.FindByRelativePath(RelativePathNormalizer.ToRelativePath(config.DevRoot, target));
        if (existing is not null)
        {
            return existing;
        }

        return await vault.RegisterProjectAsync(target, cancellationToken: cancellationToken);
    }

    private void PrintInspectionCard(ManagedProjectEntry project, CodebaseInspectionReport report)
    {
        Console.WriteLine(_loc.Format("inspect.card.header", project.RelPath));
        Console.WriteLine(_loc.Format(
            "inspect.card.volume",
            report.TotalLinesOfCode,
            report.SourceFileCount,
            report.TopLevelDirCount,
            report.SecondLevelDirCount));

        string langSummary = report.LanguageBreakdown.Count > 0
            ? string.Join(", ", report.LanguageBreakdown.Select(l => $"{l.Language} {l.SharePercent:F1}%"))
            : "N/A";
        Console.WriteLine(_loc.Format("inspect.card.languages", langSummary));
        string yesLabel = _loc.GetString("common.state.yes");
        string noLabel = _loc.GetString("common.state.no");
        Console.WriteLine(_loc.Format(
            "inspect.card.clarity",
            report.ClarityScore,
            report.HasReadme ? yesLabel : noLabel,
            report.HasArchitectureDocs ? yesLabel : noLabel,
            report.HasAutomatedTests ? yesLabel : noLabel));
        Console.WriteLine(_loc.Format(
            "inspect.card.history",
            report.GitHistory.TotalCommitCount,
            report.GitHistory.Recent30DayCommitCount,
            report.GitHistory.AverageRecentCommitMessageLength));
        Console.WriteLine(_loc.Format("inspect.card.risk", report.RiskLevel, report.RecommendedInitMode));

        if (report.RiskReasons.Count > 0)
        {
            Console.WriteLine(_loc.GetString("inspect.card.reasons"));
            foreach (string reason in report.RiskReasons)
            {
                Console.WriteLine($"    - {reason}");
            }
        }
    }

    private InitMode? DecideInitMode(CodebaseInspectionReport report, InitCliOptions options)
    {
        if (options.ExplicitMode is not null)
        {
            return options.ExplicitMode.Value;
        }

        if (options.AssumeYes || Console.IsInputRedirected)
        {
            return report.RecommendedInitMode;
        }

        if (report.RiskLevel == TokenRiskLevel.High)
        {
            Console.Write(_loc.GetString("inspect.high_risk.prompt"));
            string choice = (Console.ReadLine() ?? string.Empty).Trim();
            return choice switch
            {
                "1" => InitMode.Full,
                "3" => null,
                _ => InitMode.Lightweight,
            };
        }

        if (report.RiskLevel == TokenRiskLevel.Medium)
        {
            Console.Write(_loc.GetString("inspect.medium_risk.confirm"));
            string answer = (Console.ReadLine() ?? string.Empty).Trim();
            if (string.Equals(answer, "n", StringComparison.OrdinalIgnoreCase)
                || string.Equals(answer, "no", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return report.RecommendedInitMode;
    }

    private static InitCliOptions ParseOptions(string[] args)
    {
        InitCliOptions options = new();
        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--agent":
                    options.AgentOverride = AgentRunnerRegistry.ParseAlias(RequireNext(args, ref index, arg));
                    break;
                case "--mode":
                    options.ExplicitMode = ParseMode(RequireNext(args, ref index, arg));
                    break;
                case "--inspect-only":
                    options.InspectOnly = true;
                    break;
                case "--yes":
                case "-y":
                    options.AssumeYes = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"init 不支持参数: {arg}");
                    }

                    options.Target = arg;
                    break;
            }
        }

        return options;
    }

    private static InitMode? ParseMode(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "auto" => null,
        "full" => InitMode.Full,
        "lightweight" or "light" => InitMode.Lightweight,
        "blank" => InitMode.Blank,
        _ => throw new ArgumentException($"不支持的初始化模式: {raw}（支持: auto / full / lightweight / blank）"),
    };

    private static string RequireNext(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {optionName} 缺少对应值。");
        }

        index++;
        return args[index];
    }

    private sealed class InitCliOptions
    {
        public string? Target { get; set; }

        public AgentKind? AgentOverride { get; set; }

        public InitMode? ExplicitMode { get; set; }

        public bool InspectOnly { get; set; }

        public bool AssumeYes { get; set; }
    }
}
