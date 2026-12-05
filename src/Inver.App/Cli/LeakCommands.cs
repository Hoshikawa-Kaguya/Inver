using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Git;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 泄漏豁免（Leak Exemption）与本地跳过机密（Local-Only Skip）CLI 管理处理器（<c>inver leak</c>）。
/// </summary>
public sealed class LeakCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化防泄漏治理子命令处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务。</param>
    public LeakCommands(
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
    /// 执行 <c>inver leak &lt;list|allow|skip-local|revoke&gt;</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">子命令参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            Console.WriteLine(_loc.GetString("leak.cli.usage"));
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        return sub switch
        {
            "list" or "ls" => await RunListAsync(config, rest, cancellationToken),
            "allow" => await RunAllowAsync(config, rest, cancellationToken),
            "skip-local" or "skip" => await RunSkipLocalAsync(config, rest, cancellationToken),
            "revoke" or "rm" => await RunRevokeAsync(config, rest, cancellationToken),
            "--help" or "-h" or "help" => PrintUsage(EXIT_OK),
            _ => PrintUnknown(sub),
        };
    }

    private int PrintUsage(int exitCode)
    {
        Console.WriteLine(_loc.GetString("leak.cli.usage"));
        return exitCode;
    }

    private int PrintUnknown(string sub)
    {
        Console.Error.WriteLine(_loc.Format("leak.cli.unknown_sub", sub));
        Console.WriteLine(_loc.GetString("leak.cli.usage"));
        return EXIT_USAGE;
    }

    private async Task<int> RunListAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine(_loc.GetString("leak.cli.list_usage"));
            return EXIT_USAGE;
        }

        (VaultRepository vault, _) = await CreateEngineAsync(config, cancellationToken);
        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken);
        string worktreePath = vault.Paths.GetProjectWorktreePath(project.Id);

        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        List<LeakExemptionEntry> exemptions = manifest?.LeakExemptions ?? [];
        LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
        IReadOnlyList<LocalOnlySkipEntry> localSkips = await skipStore.ListForProjectAsync(project.Id, cancellationToken);

        Console.WriteLine(_loc.Format("leak.cli.exemptions_header", project.RelPath, exemptions.Count));
        if (exemptions.Count == 0)
        {
            Console.WriteLine("  " + _loc.GetString("leak.cli.none"));
        }
        else
        {
            foreach (LeakExemptionEntry entry in exemptions)
            {
                string detail = entry.Scope switch
                {
                    LeakExemptionScope.WholeFile => _loc.GetString("leak.scope.whole_file"),
                    LeakExemptionScope.KnownSecretValue => $"{_loc.GetString("leak.scope.known_secret_value")} ({entry.MaskedPreview})",
                    _ => $"{entry.RuleName} ({entry.MaskedPreview})",
                };
                Console.WriteLine($"  - [{entry.Id}] {entry.RelativePath} | {detail} | {entry.ApprovedByDeviceName}");
            }
        }

        Console.WriteLine();
        Console.WriteLine(_loc.Format("leak.cli.local_skips_header", project.RelPath, localSkips.Count));
        if (localSkips.Count == 0)
        {
            Console.WriteLine("  " + _loc.GetString("leak.cli.none"));
        }
        else
        {
            foreach (LocalOnlySkipEntry entry in localSkips)
            {
                Console.WriteLine($"  - [{entry.Id}] ({entry.Kind}) {entry.OriginalPath} -> {entry.LocalFilePath}");
            }
        }

        return EXIT_OK;
    }

    private async Task<int> RunAllowAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(_loc.GetString("leak.cli.allow_usage"));
            return EXIT_USAGE;
        }

        string projectTarget = args[0];
        string relPathArg = args[1];
        bool wholeFile = false;
        bool allowKnownSecret = false;
        string? reason = null;

        for (int index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--whole-file":
                    wholeFile = true;
                    break;
                case "--allow-known-secret":
                    allowKnownSecret = true;
                    break;
                case "--reason":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException(_loc.Format("cli.error.missing_option_value", "--reason"));
                    }

                    index++;
                    reason = args[index];
                    break;
                default:
                    throw new ArgumentException(_loc.Format("cli.error.unknown_option", args[index]));
            }
        }

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);
        string worktreePath = await vault.EnsureProjectWorktreeAsync(project, cancellationToken);
        string normalizedRel = RelativePathNormalizer.NormalizeRelativePath(relPathArg);

        List<LeakExemptionEntry> toAdd = [];
        string fullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
        if (wholeFile)
        {
            toAdd.Add(LeakExemptionMatcher.CreateWholeFileExemption(normalizedRel, config.DeviceName, reason));

            // 常规 WholeFile 豁免不会放行已知加密凭据；若该文件存在已知凭据命中，要求显式 --allow-known-secret 并同步记录其精确指纹。
            if (File.Exists(fullPath))
            {
                CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);
                ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
                IReadOnlyList<KnownSecretEntry> knownEntries = await secretManager.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken);

                SecretLeakScanner scanner = new();
                IReadOnlyList<SecretLeakFinding> rawFindings = await scanner.ScanFileAsync(fullPath, normalizedRel, knownEntries, cancellationToken);
                ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
                List<SecretLeakFinding> knownHits =
                [
                    .. LeakExemptionMatcher.FilterFindings(rawFindings, manifest?.LeakExemptions)
                        .Where(f => f.IsKnownProjectSecret),
                ];

                if (knownHits.Count > 0)
                {
                    if (!allowKnownSecret)
                    {
                        Console.Error.WriteLine(_loc.Format("leak.cli.whole_file_known_secret_blocked", normalizedRel, knownHits.Count));
                        return EXIT_ERROR;
                    }

                    foreach (SecretLeakFinding knownHit in knownHits)
                    {
                        toAdd.Add(LeakExemptionMatcher.CreateFindingExemption(knownHit, config.DeviceName, reason));
                    }
                }
            }
        }
        else
        {
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException(_loc.Format("leak.cli.file_not_found", normalizedRel), fullPath);
            }

            CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);
            ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
            IReadOnlyList<KnownSecretEntry> knownEntries = await secretManager.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken);

            SecretLeakScanner scanner = new();
            IReadOnlyList<SecretLeakFinding> rawFindings = await scanner.ScanFileAsync(fullPath, normalizedRel, knownEntries, cancellationToken);
            ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
            IReadOnlyList<SecretLeakFinding> activeFindings = LeakExemptionMatcher.FilterFindings(rawFindings, manifest?.LeakExemptions);

            if (activeFindings.Count == 0)
            {
                Console.WriteLine(_loc.Format("leak.cli.no_active_findings", normalizedRel));
                return EXIT_OK;
            }

            foreach (SecretLeakFinding finding in activeFindings)
            {
                if (finding.IsKnownProjectSecret && !allowKnownSecret)
                {
                    Console.Error.WriteLine(_loc.Format("leak.cli.known_secret_requires_flag", normalizedRel, finding.LineNumber));
                    return EXIT_ERROR;
                }

                toAdd.Add(LeakExemptionMatcher.CreateFindingExemption(finding, config.DeviceName, reason));
            }
        }

        int added = await engine.ApproveLeakExemptionsAsync(project.Id, toAdd, cancellationToken);
        Console.WriteLine(_loc.Format("leak.cli.allow_done", added, normalizedRel));
        return EXIT_OK;
    }

    private async Task<int> RunSkipLocalAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(_loc.GetString("leak.cli.skip_local_usage"));
            return EXIT_USAGE;
        }

        string projectTarget = args[0];
        string pathArg = args[1];
        string? reason = null;

        for (int index = 2; index < args.Length; index++)
        {
            if (string.Equals(args[index], "--reason", StringComparison.Ordinal))
            {
                if (index + 1 >= args.Length)
                {
                    throw new ArgumentException(_loc.Format("cli.error.missing_option_value", "--reason"));
                }

                index++;
                reason = args[index];
                continue;
            }

            throw new ArgumentException(_loc.Format("cli.error.unknown_option", args[index]));
        }

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);

        // 绝对路径按外部导入源登记为源地跳过；相对路径按上下文工作树内文件迁入 secrets-local/ 并移出 Git 跟踪。
        if (Path.IsPathRooted(pathArg))
        {
            string fullPath = Path.GetFullPath(pathArg);
            LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
            LocalOnlySkipEntry entry = await skipStore.AddOrUpdateAsync(
                new LocalOnlySkipEntry
                {
                    ProjectId = project.Id,
                    Kind = LocalOnlySkipKind.ImportSource,
                    OriginalPath = fullPath,
                    LocalFilePath = fullPath,
                    Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                    MarkedAtUtc = DateTimeOffset.UtcNow,
                },
                cancellationToken);
            Console.WriteLine(_loc.Format("leak.cli.skip_import_done", entry.Id, entry.LocalFilePath));
            return EXIT_OK;
        }

        LocalOnlySkipEntry quarantined = await engine.QuarantineFileAsLocalOnlySkipAsync(
            project.Id,
            pathArg,
            reason,
            cancellationToken);
        Console.WriteLine(_loc.Format("leak.cli.skip_worktree_done", quarantined.Id, quarantined.OriginalPath, quarantined.LocalFilePath));
        return EXIT_OK;
    }

    private async Task<int> RunRevokeAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(_loc.GetString("leak.cli.revoke_usage"));
            return EXIT_USAGE;
        }

        string projectTarget = args[0];
        string needle = args[1];
        bool localOnly = args.Skip(2).Any(a => string.Equals(a, "--local", StringComparison.Ordinal));

        (VaultRepository vault, SyncEngine engine) = await CreateEngineAsync(config, cancellationToken);
        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);

        if (localOnly)
        {
            LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
            bool removedLocal = await skipStore.RemoveAsync(project.Id, needle, cancellationToken);
            Console.WriteLine(removedLocal
                ? _loc.Format("leak.cli.revoke_done", needle)
                : _loc.Format("leak.cli.revoke_not_found", needle));
            return removedLocal ? EXIT_OK : EXIT_ERROR;
        }

        int removedExemptions = await engine.RevokeLeakExemptionAsync(project.Id, needle, cancellationToken);
        if (removedExemptions > 0)
        {
            Console.WriteLine(_loc.Format("leak.cli.revoke_done", needle));
            return EXIT_OK;
        }

        // 若未命中豁免记录，再回退检查本机跳过台账，避免用户漏传 --local。
        LocalOnlySkipStore fallbackStore = new(vault.Paths.VaultRoot);
        if (await fallbackStore.RemoveAsync(project.Id, needle, cancellationToken))
        {
            Console.WriteLine(_loc.Format("leak.cli.revoke_done", needle));
            return EXIT_OK;
        }

        Console.WriteLine(_loc.Format("leak.cli.revoke_not_found", needle));
        return EXIT_ERROR;
    }

    private async Task<(VaultRepository Vault, SyncEngine Engine)> CreateEngineAsync(
        LocalConfig config,
        CancellationToken cancellationToken)
    {
        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);
        CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        SyncEngine engine = new(config, _git, vault, _repoInspector, new SecretLeakScanner(), secretHook, _loc);
        return (vault, engine);
    }
}
