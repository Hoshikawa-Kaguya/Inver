using System.Globalization;
using System.Text.Json;
using Inver.Agents;
using Inver.App.Tui;
using Inver.Core;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Sync;
using Inver.Core.Update;
using Inver.Git;
using Inver.Rules;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// Inver 命令行子命令分发器。
/// </summary>
public sealed class CliDispatcher
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;
    private const int DOCTOR_UPDATE_TIMEOUT_SECONDS = 3;

    private static readonly string[] SupportedAgentBinaries = ["agy", "claude", "codex"];

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly SyncCommands _syncCommands;
    private readonly SecretCommands _secretCommands;
    private readonly LeakCommands _leakCommands;
    private readonly McpCommand _mcpCommand;
    private readonly InitCommand _initCommand;
    private readonly ImportCommand _importCommand;
    private readonly ConfigCommands _configCommands;
    private readonly UpdateCommands _updateCommands;
    private readonly AgentBindingService? _bindingServiceOverride;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化命令行分发器。
    /// </summary>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="bindingService">可选规则挂载服务（便于测试隔离本机 Agent 配置文件）。</param>
    public CliDispatcher(
        ILocalizationService? localization = null,
        AgentBindingService? bindingService = null)
    {
        _loc = localization ?? LocalizationService.Default;
        _bindingServiceOverride = bindingService;
        _git = new GitCommandRunner();
        _repoInspector = new RepoInspector(_git, _loc);
        _syncCommands = new SyncCommands(_git, _repoInspector, _loc);
        _secretCommands = new SecretCommands(_git, _repoInspector, _loc);
        _leakCommands = new LeakCommands(_git, _repoInspector, _loc);
        _mcpCommand = new McpCommand(_git, _repoInspector, _loc);
        _initCommand = new InitCommand(_git, _repoInspector, _loc);
        _importCommand = new ImportCommand(_git, _repoInspector, _loc);
        _configCommands = new ConfigCommands(_loc);
        _updateCommands = new UpdateCommands(_loc);
    }

    /// <summary>
    /// 解析命令行参数并执行对应子命令。
    /// </summary>
    /// <param name="args">原始参数数组。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程退出码。</returns>
    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        (string? globalLangOverride, string? focusProject, string[] commandArgs) = ExtractLeadingGlobalOptions(args);
        await InitializeProcessLanguageAsync(globalLangOverride, cancellationToken);

        if (commandArgs.Length == 0)
        {
            return await LaunchDefaultTuiOrUsageAsync(focusProject, cancellationToken);
        }

        string command = commandArgs[0].Trim().ToLowerInvariant();
        string[] rest = commandArgs.Length > 1 ? commandArgs[1..] : [];

        try
        {
            return command switch
            {
                "--help" or "-h" or "help" => PrintUsageAndReturnOk(),
                "--version" or "-v" or "version" => PrintVersionAndReturnOk(),
                "tui" => await LaunchTuiExplicitlyAsync(focusProject, rest, cancellationToken),
                "doctor" => await RunDoctorAsync(cancellationToken),
                "setup" => await RunSetupAsync(rest, cancellationToken),
                "config" => await _configCommands.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "scan" => await RunScanAsync(rest, cancellationToken),
                "project" => await RunProjectAsync(rest, cancellationToken),
                "init" => await _initCommand.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "import" => await _importCommand.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "status" => await RunStatusAsync(rest, cancellationToken),
                "pull" => await _syncCommands.RunPullAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "push" => await _syncCommands.RunPushAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "sync" => await _syncCommands.RunSyncAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "alert" => await _syncCommands.RunAlertAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "conflict" => await _syncCommands.RunConflictAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "secret" => await _secretCommands.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "leak" => await _leakCommands.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "rules" => await RulesCommands.RunAsync(rest, cancellationToken, _loc, _bindingServiceOverride),
                "update" => await _updateCommands.RunAsync(rest, cancellationToken),
                "mcp" => await _mcpCommand.RunAsync(await LoadRequiredConfigAsync(cancellationToken), cancellationToken),
                _ => PrintUnknownCommand(commandArgs[0]),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or InvalidDataException or KeyNotFoundException or IOException or HttpRequestException or TimeoutException or PlatformNotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            await Console.Error.WriteLineAsync(_loc.Format("cli.error.prefix", ex.Message));
            return EXIT_ERROR;
        }
    }

    private static (string? LangOverride, string? FocusProject, string[] Remaining) ExtractLeadingGlobalOptions(string[] args)
    {
        string? langOverride = null;
        string? focusProject = null;
        int cursor = 0;

        while (cursor + 1 < args.Length)
        {
            if (string.Equals(args[cursor], "--lang", StringComparison.Ordinal))
            {
                langOverride = args[cursor + 1];
                cursor += 2;
                continue;
            }

            if (string.Equals(args[cursor], "--focus", StringComparison.Ordinal))
            {
                focusProject = args[cursor + 1];
                cursor += 2;
                continue;
            }

            break;
        }

        return (langOverride, focusProject, cursor == 0 ? args : args[cursor..]);
    }

    private async Task<int> LaunchDefaultTuiOrUsageAsync(string? focusProject, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            PrintUsage();
            return EXIT_OK;
        }

        LocalConfigStore store = new();
        LocalConfig? config = await store.LoadAsync(cancellationToken);
        if (config is null)
        {
            Console.WriteLine(_loc.GetString("tui.status.not_initialized"));
            PrintUsage();
            return EXIT_OK;
        }

        InverTuiHost host = new(config, InverVersion.Current, _git, _repoInspector, _loc);
        return await host.RunAsync(focusProject, cancellationToken);
    }

    private async Task<int> LaunchTuiExplicitlyAsync(
        string? leadingFocus,
        string[] restArgs,
        CancellationToken cancellationToken)
    {
        string? focusProject = leadingFocus;
        for (int index = 0; index < restArgs.Length; index++)
        {
            if (string.Equals(restArgs[index], "--focus", StringComparison.Ordinal) && index + 1 < restArgs.Length)
            {
                index++;
                focusProject = restArgs[index];
            }
            else
            {
                throw new ArgumentException($"tui 不支持参数: {restArgs[index]}");
            }
        }

        LocalConfig config = await LoadRequiredConfigAsync(cancellationToken);
        InverTuiHost host = new(config, InverVersion.Current, _git, _repoInspector, _loc);
        return await host.RunAsync(focusProject, cancellationToken);
    }

    private async Task InitializeProcessLanguageAsync(
        string? cliLangOverride,
        CancellationToken cancellationToken)
    {
        string configLang = LocalizationService.AUTO_LANGUAGE;
        try
        {
            LocalConfigStore store = new();
            LocalConfig? cfg = await store.LoadAsync(cancellationToken);
            if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Language))
            {
                configLang = cfg.Language;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            // 配置文件损坏时仍需保持 CLI 帮助与 doctor 可正常输出错误。
        }

        string resolved = _loc.ResolveLanguage(cliLangOverride, configLang);
        _loc.SetLanguage(resolved);
    }

    private int PrintUsageAndReturnOk()
    {
        PrintUsage();
        return EXIT_OK;
    }

    private static int PrintVersionAndReturnOk()
    {
        Console.WriteLine($"inver {InverVersion.Current}");
        return EXIT_OK;
    }

    private int PrintUnknownCommand(string rawCommand)
    {
        Console.Error.WriteLine(_loc.Format("cli.error.unknown_command", rawCommand));
        PrintUsage();
        return EXIT_USAGE;
    }

    private void PrintUsage()
    {
        Console.WriteLine(_loc.Format("cli.banner", InverVersion.Current));
        Console.WriteLine();
        Console.WriteLine(_loc.GetString("cli.usage.header"));
        Console.WriteLine();
        Console.WriteLine(_loc.GetString("cli.usage.commands"));
        Console.WriteLine(_loc.GetString("cli.usage.setup"));
        Console.WriteLine(_loc.GetString("cli.usage.config"));
        Console.WriteLine(_loc.GetString("cli.usage.doctor"));
        Console.WriteLine(_loc.GetString("cli.usage.scan"));
        Console.WriteLine(_loc.GetString("cli.usage.project.add"));
        Console.WriteLine(_loc.GetString("cli.usage.project.blank"));
        Console.WriteLine(_loc.GetString("cli.usage.project.clone"));
        Console.WriteLine(_loc.GetString("cli.usage.project.move"));
        Console.WriteLine(_loc.GetString("cli.usage.init"));
        Console.WriteLine(_loc.GetString("cli.usage.import"));
        Console.WriteLine(_loc.GetString("cli.usage.status"));
        Console.WriteLine(_loc.GetString("cli.usage.pull"));
        Console.WriteLine(_loc.GetString("cli.usage.push"));
        Console.WriteLine(_loc.GetString("cli.usage.sync"));
        Console.WriteLine(_loc.GetString("cli.usage.alert"));
        Console.WriteLine(_loc.GetString("cli.usage.conflict"));
        Console.WriteLine(_loc.GetString("cli.usage.secret"));
        Console.WriteLine(_loc.GetString("cli.usage.leak"));
        Console.WriteLine(_loc.GetString("cli.usage.rules"));
        Console.WriteLine(_loc.GetString("cli.usage.update"));
        Console.WriteLine(_loc.GetString("cli.usage.mcp"));
        Console.WriteLine(_loc.GetString("cli.usage.version"));
        Console.WriteLine(_loc.GetString("cli.usage.help"));
    }

    private async Task<int> RunDoctorAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine(_loc.GetString("doctor.title"));
        bool hasFatal = false;
        string? gitVersion = await _git.GetVersionAsync(cancellationToken);
        hasFatal |= PrintGitCheck(gitVersion, _loc);
        hasFatal |= await PrintLocalConfigCheckAsync(_loc, cancellationToken);

        Console.WriteLine(_loc.GetString("doctor.agents.header"));
        AgentBindingService bindingService = _bindingServiceOverride ?? new AgentBindingService(localization: _loc);
        IReadOnlyList<AgentBindingStatus> bindingStatuses = await bindingService
            .InspectAsync(cancellationToken: cancellationToken);
        Dictionary<string, AgentBindingStatus> bindingByBinary = bindingStatuses
            .ToDictionary(item => item.Target.CliBinaryName, StringComparer.OrdinalIgnoreCase);

        foreach (string binary in SupportedAgentBinaries)
        {
            string? resolvedPath = AgentExecutableLocator.FindInPath(binary);
            string cliStatus = resolvedPath is null
                ? _loc.GetString("doctor.agents.missing")
                : _loc.Format("doctor.agents.ready", resolvedPath);
            Console.WriteLine($"  {binary,-8} : {cliStatus}");

            if (bindingByBinary.TryGetValue(binary, out AgentBindingStatus? binding))
            {
                string ruleLabel = binding.RulesInstalled
                    ? _loc.Format("rules.state.installed", binding.RulesVersion, binding.RulesLanguageCode ?? "legacy")
                    : _loc.GetString("rules.state.none");
                string mcpLabel = RulesCommands.FormatMcpStatusLabel(binding, _loc);
                Console.WriteLine($"             {_loc.Format("doctor.agents.binding", ruleLabel, mcpLabel)}");

                if (binding.HasBrokenMcpCommand)
                {
                    string cmdDisplay = RulesCommands.FormatMcpCommandDisplay(binding, _loc);
                    Console.WriteLine($"             {_loc.Format("doctor.agents.mcp_broken", cmdDisplay)}");
                }
            }
        }

        await PrintUpdateCheckAsync(_loc, cancellationToken);
        return hasFatal ? EXIT_ERROR : EXIT_OK;
    }

    private static async Task PrintUpdateCheckAsync(ILocalizationService loc, CancellationToken cancellationToken)
    {
        Console.WriteLine(loc.GetString("doctor.update.header"));

        LocalConfig? config = null;
        try
        {
            LocalConfigStore store = new();
            config = await store.LoadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            // 配置损坏时仍按默认安全边界尝试展示版本行。
        }

        if (config is not null && !UpdateStateStore.ShouldAutoCheck(config))
        {
            Console.WriteLine(loc.Format("doctor.update.skipped_local", InverVersion.Current));
            return;
        }

        try
        {
            using SelfUpdateService updateService = new();
            UpdateCheckResult result = await updateService.CheckForUpdateAsync(
                new UpdateCheckOptions
                {
                    UseCooldownCache = false,
                    PersistState = true,
                    Timeout = TimeSpan.FromSeconds(DOCTOR_UPDATE_TIMEOUT_SECONDS),
                },
                cancellationToken);

            if (result.UpdateAvailable)
            {
                Console.WriteLine(loc.Format("doctor.update.available", result.CurrentVersion, result.LatestVersion));
            }
            else
            {
                Console.WriteLine(loc.Format("doctor.update.uptodate", result.CurrentVersion));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException or InvalidOperationException or InvalidDataException or FormatException)
        {
            // doctor 体检版本检查属于非关键在线探针，离线或超时绝不返回非零退出码。
            Console.WriteLine(loc.Format("doctor.update.skipped_offline", InverVersion.Current));
        }
    }

    private static bool PrintGitCheck(string? gitVersion, ILocalizationService loc)
    {
        if (gitVersion is null)
        {
            Console.WriteLine(loc.GetString("doctor.git.missing"));
            return true;
        }

        Console.WriteLine(loc.Format("doctor.git.ok", gitVersion));
        return false;
    }

    private static async Task<bool> PrintLocalConfigCheckAsync(ILocalizationService loc, CancellationToken cancellationToken)
    {
        LocalConfigStore configStore = new();
        if (!configStore.Exists)
        {
            Console.WriteLine(loc.Format("doctor.config.missing", configStore.ConfigPath));
            return false;
        }

        LocalConfig? config = await configStore.LoadAsync(cancellationToken);
        if (config is null)
        {
            Console.WriteLine(loc.Format("doctor.config.invalid", configStore.ConfigPath));
            return true;
        }

        string modeLabel = config.Mode == VaultMode.Local
            ? loc.GetString("doctor.mode.local")
            : loc.Format("doctor.mode.synced", config.VaultRemote ?? "N/A");
        Console.WriteLine(loc.Format("doctor.config.ok", config.DeviceName, modeLabel, config.Language));
        string devRootState = Directory.Exists(config.DevRoot)
            ? loc.GetString("common.state.exists")
            : loc.GetString("common.state.missing");
        string bareRepoState = Directory.Exists(new VaultPaths(config.VaultPath).BareRepoPath)
            ? loc.GetString("common.state.exists")
            : loc.GetString("common.state.missing");
        Console.WriteLine(loc.Format("doctor.devroot", config.DevRoot, devRootState));
        Console.WriteLine(loc.Format("doctor.vault", config.VaultPath, bareRepoState));

        KeyStoreStatus keyStatus = new CrossPlatformKeyStore(config.VaultPath, localization: loc).GetStatus();
        string keyState = keyStatus.IsAvailable ? loc.GetString("doctor.state.ok") : loc.GetString("doctor.state.warn");
        Console.WriteLine(loc.Format("doctor.keystore", keyState, keyStatus.BackendName, keyStatus.SecurityNote));
        return false;
    }

    private async Task<int> RunSetupAsync(string[] args, CancellationToken cancellationToken)
    {
        string? devRoot = null;
        string? vaultPath = null;
        string? vaultRemote = null;
        string? deviceName = null;
        string? explicitLanguage = null;
        bool forceLocal = false;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--dev-root":
                    devRoot = ReadNextValue(args, ref index, arg);
                    break;
                case "--vault-path":
                    vaultPath = ReadNextValue(args, ref index, arg);
                    break;
                case "--remote":
                    vaultRemote = ReadNextValue(args, ref index, arg);
                    break;
                case "--device-name":
                    deviceName = ReadNextValue(args, ref index, arg);
                    break;
                case "--lang":
                    explicitLanguage = _loc.NormalizeConfigSetting(ReadNextValue(args, ref index, arg));
                    break;
                case "--local":
                    forceLocal = true;
                    break;
                default:
                    throw new ArgumentException($"setup 不支持参数: {arg}");
            }
        }

        LocalConfigStore configStore = new();
        LocalConfig? existing = await configStore.LoadAsync(cancellationToken);

        devRoot ??= PromptIfMissing("本机开发根目录 (Dev Root)", existing?.DevRoot ?? Directory.GetCurrentDirectory());
        deviceName ??= PromptIfMissing("本机设备名称", existing?.DeviceName ?? Environment.MachineName);
        vaultPath ??= string.IsNullOrWhiteSpace(existing?.VaultPath)
            ? LocalConfigStore.GetDefaultVaultPath()
            : existing.VaultPath;

        (VaultMode mode, string? effectiveRemote) = ResolveSetupModeAndRemote(forceLocal, vaultRemote, existing);

        LocalConfig config = existing ?? new LocalConfig();
        config.DeviceId = string.IsNullOrWhiteSpace(config.DeviceId)
            ? $"dev-{Guid.NewGuid():N}"[..12]
            : config.DeviceId;
        config.DeviceName = deviceName.Trim();
        config.DevRoot = RelativePathNormalizer.NormalizeRootPath(devRoot);
        config.VaultPath = RelativePathNormalizer.NormalizeRootPath(vaultPath);
        config.VaultRemote = effectiveRemote;
        config.Mode = mode;
        if (explicitLanguage is not null)
        {
            config.Language = explicitLanguage;
        }

        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(fetchRemote: true, cancellationToken);
        await configStore.SaveAsync(config, cancellationToken);

        Console.WriteLine("[Inver] 初始化完成:");
        Console.WriteLine($"  配置文件   : {configStore.ConfigPath}");
        Console.WriteLine($"  设备标识   : {config.DeviceName} ({config.DeviceId})");
        Console.WriteLine($"  开发根目录 : {config.DevRoot}");
        Console.WriteLine($"  基准库路径 : {config.VaultPath}");
        Console.WriteLine($"  同步模式   : {(config.Mode == VaultMode.Local ? "纯本地保密模式" : $"远端同步 ({config.VaultRemote})")}");
        if (!vault.IsLocalOnlyMode)
        {
            string? remoteDefault = await vault.TryDetectRemoteDefaultBranchAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(remoteDefault))
            {
                Console.WriteLine(_loc.Format("setup.remote_head_unbound", ProjectIdGenerator.META_BRANCH_NAME));
            }
        }

        Console.WriteLine("提示: 可运行 `inver scan` 发现开发根目录下的已有 Git 工程。");
        return EXIT_OK;
    }

    private async Task<int> RunScanAsync(string[] args, CancellationToken cancellationToken)
    {
        LocalConfig config = await LoadRequiredConfigAsync(cancellationToken);
        int maxDepth = config.ScanMaxDepth;

        for (int index = 0; index < args.Length; index++)
        {
            if (args[index] != "--depth")
            {
                throw new ArgumentException($"scan 不支持参数: {args[index]}");
            }

            string rawDepth = ReadNextValue(args, ref index, "--depth");
            if (!int.TryParse(rawDepth, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxDepth) || maxDepth < 1)
            {
                throw new ArgumentException($"无效的扫描深度: {rawDepth}");
            }
        }

        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        if (!vault.IsLocalOnlyMode)
        {
            VaultMetaSyncResult metaResult = await vault.TrySyncMetaWithRemoteAsync(
                networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                pushIfAhead: true,
                cancellationToken: cancellationToken);
            if (!metaResult.IsSuccess)
            {
                Console.WriteLine(_loc.Format("cli.scan.meta_sync_fallback", metaResult.ErrorMessage ?? string.Empty));
            }
            else if (metaResult.MetaPushFailed)
            {
                Console.WriteLine(_loc.Format("tui.status.meta_push_warn", metaResult.PushWarningMessage ?? string.Empty));
            }
        }

        VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
        IEnumerable<string> registeredPaths = registry.Projects
            .Where(entry => !entry.Archived)
            .Select(entry => entry.RelPath);

        IReadOnlyList<DiscoveredRepo> repos = DevRootScanner.Scan(config.DevRoot, maxDepth, registeredPaths);
        Console.WriteLine($"开发根目录: {config.DevRoot}（最大深度 {maxDepth}，共发现 {repos.Count} 个 Git 仓库）");

        foreach (DiscoveredRepo repo in repos)
        {
            string tag = repo.AlreadyRegistered ? "[已纳管]" : "[未纳管]";
            Console.WriteLine($"  {tag} {repo.RelPath}");
        }

        return EXIT_OK;
    }

    private async Task<int> RunProjectAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: inver project <add|blank|clone|move> <path-or-id> [target-rel-path]");
            return EXIT_USAGE;
        }

        string subCommand = args[0].Trim().ToLowerInvariant();
        string target = args[1];

        LocalConfig config = await LoadRequiredConfigAsync(cancellationToken);
        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        switch (subCommand)
        {
            case "add":
            {
                ManagedProjectEntry entry = await vault.RegisterProjectAsync(target, cancellationToken: cancellationToken);
                Console.WriteLine($"[Inver] 已纳管工程: {entry.RelPath} (id={entry.Id}, branch={entry.Branch}, initialized={entry.Initialized})");
                return EXIT_OK;
            }
            case "blank":
            {
                (string worktreePath, ProjectManifest manifest) = await vault.InitializeProjectSpaceAsync(
                    target,
                    cancellationToken: cancellationToken);
                string anchorSha = manifest.Anchor is { IsUnborn: true } || string.IsNullOrWhiteSpace(manifest.Anchor?.ShortSha)
                    ? _loc.GetString("health.unborn_sha")
                    : manifest.Anchor.ShortSha;
                Console.WriteLine($"[Inver] 已创建工程上下文空白骨架: {manifest.RelPath}");
                Console.WriteLine($"  工作树路径 : {worktreePath}");
                Console.WriteLine($"  初始锚点   : [{manifest.Anchor?.Branch}] {anchorSha}");
                return EXIT_OK;
            }
            case "clone":
            {
                ManagedProjectEntry entry = await vault.ResolveRegisteredProjectAsync(target, cancellationToken);
                if (string.IsNullOrWhiteSpace(entry.RepoUrl))
                {
                    throw new InvalidOperationException($"受管工程 {entry.RelPath} 未记录 repoUrl，请手动克隆。");
                }

                string localPath = RelativePathNormalizer.ResolveLocalPath(config.DevRoot, entry.RelPath);
                if (Directory.Exists(localPath))
                {
                    throw new InvalidOperationException($"目标目录已存在，取消克隆: {localPath}");
                }

                GitCommandResult cloneRes = await _repoInspector.CloneAsync(entry.RepoUrl, localPath, cancellationToken);
                cloneRes.EnsureSuccess($"克隆工程 {entry.RelPath}");
                Console.WriteLine($"[Inver] 已克隆至 {localPath}");
                return EXIT_OK;
            }
            case "move":
            {
                if (args.Length < 3)
                {
                    Console.Error.WriteLine("用法: inver project move <path-or-id> <target-rel-path> [--on-rollback-conflict skip|overwrite]");
                    return EXIT_USAGE;
                }

                string rawTargetRel = args[2];
                RollbackConflictDecision? nonInteractiveConflictPolicy = null;
                for (int index = 3; index < args.Length; index++)
                {
                    if (string.Equals(args[index], "--on-rollback-conflict", StringComparison.Ordinal))
                    {
                        string policyValue = ReadNextValue(args, ref index, args[index]);
                        nonInteractiveConflictPolicy = SyncCommands.ParseRollbackConflictPolicy(policyValue);
                    }
                    else
                    {
                        throw new ArgumentException($"project move 不支持参数: {args[index]}");
                    }
                }

                ManagedProjectEntry current = await vault.ResolveRegisteredProjectAsync(target, cancellationToken);
                string resolvedTarget = SyncBlockDialogs.TryResolveRelocateTargetInput(current.RelPath, rawTargetRel)
                    ?? rawTargetRel;

                DirectoryMoveOptions moveOptions = new()
                {
                    ResolveRollbackConflictAsync = SyncCommands.CreateCliRollbackConflictResolver(
                        nonInteractiveConflictPolicy,
                        _loc),
                };

                ProjectMoveOperationResult moveResult = await vault.MoveProjectAsync(
                    current.Id,
                    resolvedTarget,
                    moveOptions,
                    pushMetaIfSynced: true,
                    cancellationToken: cancellationToken);

                if (!moveResult.Succeeded)
                {
                    await Console.Error.WriteLineAsync(_loc.Format("cli.error.prefix", moveResult.ErrorMessage ?? _loc.GetString("relocate.error.move_failed")));
                    if (moveResult.MoveResult is { RolledBack: true } rollback)
                    {
                        await Console.Error.WriteLineAsync(_loc.Format(
                            "relocate.rollback.summary",
                            rollback.RestoredFileCount,
                            rollback.RollbackOverwrittenCount,
                            rollback.RollbackSkippedFiles.Count));
                    }

                    return EXIT_ERROR;
                }

                Console.WriteLine(_loc.Format("relocate.cli.done", moveResult.OldRelPath, moveResult.NewRelPath, moveResult.Project.Id));
                return EXIT_OK;
            }
            default:
                Console.Error.WriteLine($"[Inver] 未知 project 子命令: {subCommand}");
                return EXIT_USAGE;
        }
    }

    private async Task<int> RunStatusAsync(string[] args, CancellationToken cancellationToken)
    {
        bool fetch = false;
        bool asJson = false;
        string? targetProject = null;

        foreach (string arg in args)
        {
            switch (arg)
            {
                case "--fetch":
                    fetch = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ArgumentException($"status 不支持参数: {arg}");
                    }

                    targetProject = arg;
                    break;
            }
        }

        LocalConfig config = await LoadRequiredConfigAsync(cancellationToken);
        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        IReadOnlyList<FourWayStatus> statuses;
        if (targetProject is not null)
        {
            ManagedProjectEntry entry = await vault.ResolveRegisteredProjectAsync(targetProject, cancellationToken);
            FourWayStatus single = await vault.InspectFourWayStatusAsync(entry, fetchRemotes: fetch, cancellationToken: cancellationToken);
            statuses = [single];
        }
        else
        {
            statuses = await vault.InspectAllStatusesAsync(fetchRemotes: fetch, cancellationToken: cancellationToken);
        }

        if (asJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(statuses, InverJsonOptions.Default));
            return EXIT_OK;
        }

        if (statuses.Count == 0)
        {
            Console.WriteLine("当前尚无受管工程。请运行 `inver scan` 与 `inver project add <path>` 纳管工程。");
            return EXIT_OK;
        }

        foreach (FourWayStatus status in statuses)
        {
            string badge = TuiDashboardFormatter.GetHealthBadge(status.Health, _loc);
            string healthDisplay = TuiDashboardFormatter.FormatHealthText(status.Health, _loc);
            Console.WriteLine($"{badge} {status.Project.RelPath} ({healthDisplay})");
            Console.WriteLine($"    摘要: {status.Summary}");
            Console.WriteLine($"    建议: {status.RecommendedAction}");
            if (status.StaleEvidenceCount > 0)
            {
                Console.WriteLine($"    提醒: 存在 {status.StaleEvidenceCount} 个归属已完结阶段的活跃证据待清理或降级");
            }
        }

        return EXIT_OK;
    }

    private static (VaultMode Mode, string? Remote) ResolveSetupModeAndRemote(
        bool forceLocal,
        string? explicitRemote,
        LocalConfig? existing)
    {
        if (forceLocal)
        {
            return (VaultMode.Local, null);
        }

        if (!string.IsNullOrWhiteSpace(explicitRemote))
        {
            return (VaultMode.Synced, explicitRemote.Trim());
        }

        if (existing is not null)
        {
            return (existing.Mode, existing.Mode == VaultMode.Local ? null : existing.VaultRemote?.Trim());
        }

        string? inputRemote = PromptOptional("基准远端 Git 地址（留空即启用纯本地保密模式）", null);
        return string.IsNullOrWhiteSpace(inputRemote)
            ? (VaultMode.Local, null)
            : (VaultMode.Synced, inputRemote.Trim());
    }

    private async Task<LocalConfig> LoadRequiredConfigAsync(CancellationToken cancellationToken)
    {
        LocalConfigStore store = new();
        LocalConfig? config = await store.LoadAsync(cancellationToken);
        if (config is null)
        {
            throw new InvalidOperationException(_loc.GetString("cli.error.not_initialized"));
        }

        return config;
    }

    private static string ReadNextValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {optionName} 缺少对应值。");
        }

        index++;
        return args[index];
    }

    private static string PromptIfMissing(string label, string defaultValue)
    {
        if (Console.IsInputRedirected)
        {
            return defaultValue;
        }

        Console.Write($"{label} [{defaultValue}]: ");
        string? line = Console.ReadLine();
        return string.IsNullOrWhiteSpace(line) ? defaultValue : line.Trim();
    }

    private static string? PromptOptional(string label, string? defaultValue)
    {
        if (Console.IsInputRedirected)
        {
            return defaultValue;
        }

        string hint = string.IsNullOrWhiteSpace(defaultValue) ? "留空=纯本地" : defaultValue;
        Console.Write($"{label} [{hint}]: ");
        string? line = Console.ReadLine();
        return string.IsNullOrWhiteSpace(line) ? defaultValue : line.Trim();
    }

    internal static string ResolveCurrentExecutable()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return "inver";
    }
}
