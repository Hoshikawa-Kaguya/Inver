using System.Globalization;
using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Inver.Core.Update;

namespace Inver.App.Cli;

/// <summary>
/// 版本检查与原地自更新 CLI 子命令处理器（<c>inver update</c>）。
/// </summary>
public sealed class UpdateCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化更新命令处理器。
    /// </summary>
    /// <param name="localization">多语言服务。</param>
    public UpdateCommands(ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);
        _loc = localization;
    }

    /// <summary>
    /// 执行 <c>inver update</c> 命令。
    /// </summary>
    /// <param name="args">命令参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程退出码。</returns>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (!TryParseArguments(args, out ParsedUpdateArgs? parsed, out bool showHelp))
        {
            Console.WriteLine(_loc.GetString("update.cli.usage"));
            return EXIT_USAGE;
        }

        if (showHelp)
        {
            Console.WriteLine(_loc.GetString("update.cli.usage"));
            return EXIT_OK;
        }

        ParsedUpdateArgs options = parsed!; // SAFE: TryParseArguments 返回 true 且 showHelp 为 false 时 parsed 非空。
        using SelfUpdateService service = new();

        if (!options.AsJson)
        {
            Console.WriteLine(_loc.GetString("update.cli.checking"));
        }

        UpdateCheckResult checkResult = await service.CheckForUpdateAsync(
            new UpdateCheckOptions
            {
                TargetVersion = options.TargetVersion,
                IncludePrerelease = options.IncludePrerelease,
                SourceOverride = options.SourceOverride,
                UseCooldownCache = false,
                PersistState = true,
            },
            cancellationToken);

        if (options.CheckOnly)
        {
            if (options.AsJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(checkResult, InverJsonOptions.Default));
                return EXIT_OK;
            }

            PrintCheckSummary(checkResult);
            return EXIT_OK;
        }

        bool isExplicitVersionSwitch = !string.IsNullOrWhiteSpace(options.TargetVersion)
            && !string.Equals(checkResult.CurrentVersion, checkResult.LatestVersion, StringComparison.OrdinalIgnoreCase);

        if (!checkResult.UpdateAvailable && !isExplicitVersionSwitch)
        {
            if (options.AsJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(checkResult, InverJsonOptions.Default));
            }
            else
            {
                Console.WriteLine(_loc.Format("update.cli.uptodate", checkResult.CurrentVersion));
            }

            return EXIT_OK;
        }

        if (!options.AsJson)
        {
            PrintCheckSummary(checkResult);
        }

        if (!ConfirmRiskyTransitionIfNeeded(checkResult, options.AssumeYes, out int confirmExitCode))
        {
            return confirmExitCode;
        }

        SelfUpdateTargetGuard guard = SelfUpdateService.ValidateSelfUpdateTarget();
        if (!guard.CanSelfUpdate)
        {
            await Console.Error.WriteLineAsync(_loc.Format("cli.error.prefix", FormatGuardReason(guard, _loc)));
            return EXIT_ERROR;
        }

        int lastReportedPercent = -10;
        UpdateProgressStage? lastStage = null;
        IProgress<UpdateProgressReport>? progress = options.AsJson
            ? null
            : new SynchronousProgress<UpdateProgressReport>(report =>
            {
                PrintProgress(report, ref lastStage, ref lastReportedPercent);
            });

        SelfUpdateApplyResult applyResult = await service.ApplyUpdateAsync(checkResult, progress, cancellationToken);

        if (options.AsJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(applyResult, InverJsonOptions.Default));
            return EXIT_OK;
        }

        Console.WriteLine(_loc.Format(
            "update.cli.done",
            applyResult.PreviousVersion,
            applyResult.InstalledVersion,
            applyResult.ExecutablePath));

        if (!string.IsNullOrWhiteSpace(applyResult.BackupPath))
        {
            Console.WriteLine(_loc.Format("update.cli.done_backup_note", applyResult.BackupPath));
        }

        Console.WriteLine(_loc.GetString("update.cli.done_mcp_hint"));

        if (applyResult.OutdatedAgentRules.Count > 0)
        {
            string agentNames = string.Join(
                ", ",
                applyResult.OutdatedAgentRules.Select(item =>
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{item.AgentName} (v{item.InstalledRuleVersion}→v{item.TargetRuleVersion})")));
            Console.WriteLine(_loc.Format("update.cli.done_rules_outdated", agentNames));
        }

        return EXIT_OK;
    }

    /// <summary>
    /// 将原地自更新环境门禁原因格式化为本地化用户提示。
    /// </summary>
    /// <param name="guard">门禁检查结果。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>面向用户的说明文本。</returns>
    public static string FormatGuardReason(SelfUpdateTargetGuard guard, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(loc);

        return guard.Reason switch
        {
            SelfUpdateGuardReason.RunningUnderDotnetHost => loc.GetString("update.cli.guard.dotnet_host"),
            SelfUpdateGuardReason.NotSingleFileBuild => loc.GetString("update.cli.guard.not_single_file"),
            SelfUpdateGuardReason.TargetDirectoryNotWritable => loc.Format("update.cli.guard.not_writable", guard.ExecutablePath),
            _ => loc.GetString("update.cli.guard.unknown_path"),
        };
    }

    /// <summary>
    /// 将字节数格式化为人类可读的 KB / MB 字符串。
    /// </summary>
    /// <param name="bytes">字节数。</param>
    /// <returns>格式化后的大小字符串。</returns>
    public static string FormatByteSize(long bytes)
    {
        const double KIB = 1024.0;
        const double MIB = 1024.0 * 1024.0;

        if (bytes >= MIB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MIB:F1} MiB");
        }

        if (bytes >= KIB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / KIB:F1} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    private void PrintCheckSummary(UpdateCheckResult result)
    {
        if (result.UpdateAvailable)
        {
            Console.WriteLine(_loc.Format(
                "update.cli.available",
                result.CurrentVersion,
                result.LatestVersion,
                result.ReleaseUrl));
        }
        else if (result.IsDowngrade)
        {
            Console.WriteLine(_loc.Format(
                "update.cli.current_and_latest",
                result.CurrentVersion,
                result.LatestVersion,
                result.SourceLabel));
        }
        else
        {
            Console.WriteLine(_loc.Format("update.cli.uptodate", result.CurrentVersion));
        }

        if (!string.IsNullOrWhiteSpace(result.ReleaseNotes))
        {
            Console.WriteLine(_loc.GetString("update.cli.release_notes_header"));
            Console.WriteLine(result.ReleaseNotes);
        }
        else if (result.UpdateAvailable)
        {
            Console.WriteLine(_loc.GetString("update.cli.release_notes_empty"));
        }
    }

    private bool ConfirmRiskyTransitionIfNeeded(
        UpdateCheckResult checkResult,
        bool assumeYes,
        out int exitCode)
    {
        exitCode = EXIT_OK;
        if (assumeYes || (!checkResult.IsMajorUpgrade && !checkResult.IsDowngrade))
        {
            return true;
        }

        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine(_loc.Format("cli.error.prefix", _loc.GetString("update.cli.noninteractive_confirm_required")));
            exitCode = EXIT_ERROR;
            return false;
        }

        string promptKey = checkResult.IsDowngrade ? "update.cli.confirm_downgrade" : "update.cli.confirm_major";
        Console.Write(_loc.Format(promptKey, checkResult.CurrentVersion, checkResult.LatestVersion));
        string? answer = Console.ReadLine()?.Trim();
        if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(_loc.GetString("update.cli.cancelled"));
            exitCode = EXIT_OK;
            return false;
        }

        return true;
    }

    private void PrintProgress(
        UpdateProgressReport report,
        ref UpdateProgressStage? lastStage,
        ref int lastReportedPercent)
    {
        if (report.Stage == UpdateProgressStage.Downloading)
        {
            if (report.TotalBytes is > 0)
            {
                int percent = (int)Math.Clamp((report.BytesReceived * 100L) / report.TotalBytes.Value, 0L, 100L);
                if (percent < 100 && percent - lastReportedPercent < 20)
                {
                    return;
                }

                lastReportedPercent = percent;
                Console.WriteLine(_loc.Format(
                    "update.cli.stage.downloading",
                    FormatByteSize(report.BytesReceived),
                    FormatByteSize(report.TotalBytes.Value),
                    percent));
            }
            else if (lastStage != UpdateProgressStage.Downloading)
            {
                Console.WriteLine(_loc.Format("update.cli.stage.downloading_unknown", FormatByteSize(report.BytesReceived)));
            }

            lastStage = report.Stage;
            return;
        }

        if (lastStage == report.Stage)
        {
            return;
        }

        lastStage = report.Stage;
        string? key = report.Stage switch
        {
            UpdateProgressStage.FetchingChecksum => "update.cli.stage.checksum",
            UpdateProgressStage.VerifyingChecksum => "update.cli.stage.verifying_checksum",
            UpdateProgressStage.VerifyingBinary => "update.cli.stage.verifying_binary",
            UpdateProgressStage.ReplacingBinary => "update.cli.stage.replacing",
            UpdateProgressStage.ProbingAgentRules => "update.cli.stage.probing_rules",
            _ => null,
        };

        if (key is not null)
        {
            Console.WriteLine(_loc.GetString(key));
        }
    }

    private bool TryParseArguments(string[] args, out ParsedUpdateArgs? parsed, out bool showHelp)
    {
        parsed = null;
        showHelp = false;

        bool checkOnly = false;
        bool includePrerelease = false;
        bool assumeYes = false;
        bool asJson = false;
        string? targetVersion = null;
        string? sourceOverride = null;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--help" or "-h":
                    showHelp = true;
                    return true;
                case "--check":
                    checkOnly = true;
                    break;
                case "--prerelease":
                    includePrerelease = true;
                    break;
                case "--yes" or "-y":
                    assumeYes = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                case "--version":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException(_loc.Format("cli.error.missing_option_value", arg));
                    }

                    index++;
                    targetVersion = args[index].Trim();
                    _ = SemVersion.Parse(targetVersion);
                    break;
                case "--source":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException(_loc.Format("cli.error.missing_option_value", arg));
                    }

                    index++;
                    sourceOverride = args[index].Trim();
                    break;
                default:
                    throw new ArgumentException(_loc.Format("cli.error.unknown_option", arg));
            }
        }

        parsed = new ParsedUpdateArgs
        {
            CheckOnly = checkOnly,
            IncludePrerelease = includePrerelease,
            AssumeYes = assumeYes,
            AsJson = asJson,
            TargetVersion = targetVersion,
            SourceOverride = sourceOverride,
        };
        return true;
    }

    private sealed class ParsedUpdateArgs
    {
        public bool CheckOnly { get; init; }

        public bool IncludePrerelease { get; init; }

        public bool AssumeYes { get; init; }

        public bool AsJson { get; init; }

        public string? TargetVersion { get; init; }

        public string? SourceOverride { get; init; }
    }

    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public SynchronousProgress(Action<T> handler)
        {
            _handler = handler;
        }

        public void Report(T value) => _handler(value);
    }
}
