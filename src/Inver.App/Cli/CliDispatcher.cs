using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Paths;
using Inver.Core.Sync;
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

    private static readonly string[] SupportedAgentBinaries = ["agy", "claude", "codex"];

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly SyncCommands _syncCommands;
    private readonly SecretCommands _secretCommands;
    private readonly McpCommand _mcpCommand;

    /// <summary>
    /// 初始化命令行分发器。
    /// </summary>
    public CliDispatcher()
    {
        _git = new GitCommandRunner();
        _repoInspector = new RepoInspector(_git);
        _syncCommands = new SyncCommands(_git, _repoInspector);
        _secretCommands = new SecretCommands(_git, _repoInspector);
        _mcpCommand = new McpCommand(_git, _repoInspector);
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

        if (args.Length == 0)
        {
            PrintUsage();
            return EXIT_OK;
        }

        string command = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        try
        {
            return command switch
            {
                "--help" or "-h" or "help" => PrintUsageAndReturnOk(),
                "--version" or "-v" or "version" => PrintVersionAndReturnOk(),
                "doctor" => await RunDoctorAsync(cancellationToken),
                "setup" => await RunSetupAsync(rest, cancellationToken),
                "scan" => await RunScanAsync(rest, cancellationToken),
                "project" => await RunProjectAsync(rest, cancellationToken),
                "status" => await RunStatusAsync(rest, cancellationToken),
                "pull" => await _syncCommands.RunPullAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "push" => await _syncCommands.RunPushAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "sync" => await _syncCommands.RunSyncAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "alert" => await _syncCommands.RunAlertAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "conflict" => await _syncCommands.RunConflictAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "secret" => await _secretCommands.RunAsync(await LoadRequiredConfigAsync(cancellationToken), rest, cancellationToken),
                "rules" => await RulesCommands.RunAsync(rest, cancellationToken),
                "mcp" => await _mcpCommand.RunAsync(await LoadRequiredConfigAsync(cancellationToken), cancellationToken),
                _ => PrintUnknownCommand(args[0]),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or IOException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            await Console.Error.WriteLineAsync($"[Inver] 错误: {ex.Message}");
            return EXIT_ERROR;
        }
    }

    private static int PrintUsageAndReturnOk()
    {
        PrintUsage();
        return EXIT_OK;
    }

    private static int PrintVersionAndReturnOk()
    {
        string version = GetAssemblyVersion();
        Console.WriteLine($"inver {version}");
        return EXIT_OK;
    }

    private static int PrintUnknownCommand(string rawCommand)
    {
        Console.Error.WriteLine($"[Inver] 未知命令: {rawCommand}");
        PrintUsage();
        return EXIT_USAGE;
    }

    private static void PrintUsage()
    {
        string version = GetAssemblyVersion();
        Console.WriteLine($"Inver (逆元) v{version} — 跨设备、多 Agent 工程上下文同步与版本治理工具");
        Console.WriteLine();
        Console.WriteLine("用法: inver <command> [options]");
        Console.WriteLine();
        Console.WriteLine("可用命令:");
        Console.WriteLine("  setup [options]             初始化本机配置与基准库（支持 --dev-root / --vault-path / --remote / --local / --device-name）");
        Console.WriteLine("  doctor                      体检本机 git、配置、基准库与主流 Agent CLI 可用性");
        Console.WriteLine("  scan [--depth <n>]          扫描开发根目录下的本地 Git 仓库并展示纳管状态");
        Console.WriteLine("  project add <path>          将指定工程纳入基准库注册表（待初始化）");
        Console.WriteLine("  project blank <path-or-id>  为受管工程创建独立孤儿分支与零 Token 空白规范骨架");
        Console.WriteLine("  project clone <path-or-id>  按注册表记录的 repoUrl 一键克隆本机缺失的受管工程");
        Console.WriteLine("  status [target] [options]   查看全部或单个受管工程的四方状态（支持 --fetch / --json）");
        Console.WriteLine("  pull [target] [options]     拉取基准远端、对齐代码并静默解密本机凭据");
        Console.WriteLine("  push [target] [options]     校验前置护栏、防泄漏扫描后推送工程上下文");
        Console.WriteLine("  sync [target] [options]     智能判定并执行安全的双向同步");
        Console.WriteLine("  alert <list|record>         查看或写入跨机同步告警（Sync Alert）");
        Console.WriteLine("  conflict <list|resolve>     查看三方上下文冲突并按策略解决");
        Console.WriteLine("  secret <subcommand>         管理 E2EE 加密凭据、解锁系统密钥链与轮换主口令");
        Console.WriteLine("  rules <status|inject|eject> 管理 Antigravity / Claude Code / Codex 规则挂载与 MCP 注册");
        Console.WriteLine("  mcp                         启动内置 stdio MCP Server（供各 AI Agent 自动调用）");
        Console.WriteLine("  --version, -v               显示版本号");
        Console.WriteLine("  --help, -h                  显示帮助");
    }

    private async Task<int> RunDoctorAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine("=== Inver 环境体检 ===");
        bool hasFatal = false;
        string? gitVersion = await _git.GetVersionAsync(cancellationToken);
        hasFatal |= PrintGitCheck(gitVersion);
        hasFatal |= await PrintLocalConfigCheckAsync(cancellationToken);

        Console.WriteLine("--- 本机 AI Agent CLI 与规则挂载探测 ---");
        IReadOnlyList<AgentBindingStatus> bindingStatuses = await new AgentBindingService().InspectAsync(cancellationToken: cancellationToken);
        Dictionary<string, AgentBindingStatus> bindingByBinary = bindingStatuses
            .ToDictionary(item => item.Target.CliBinaryName, StringComparer.OrdinalIgnoreCase);

        foreach (string binary in SupportedAgentBinaries)
        {
            string? resolvedPath = FindExecutableInPath(binary);
            string cliStatus = resolvedPath is null ? "[未安装]" : $"[已就绪] {resolvedPath}";
            string bindingNote = bindingByBinary.TryGetValue(binary, out AgentBindingStatus? binding)
                ? $"规则={(binding.RulesInstalled ? $"v{binding.RulesVersion}" : "未挂载")}, MCP={(binding.McpRegistered ? "已注册" : "未注册")}"
                : string.Empty;
            Console.WriteLine($"  {binary,-8} : {cliStatus}");
            if (!string.IsNullOrEmpty(bindingNote))
            {
                Console.WriteLine($"             挂载状态: {bindingNote}");
            }
        }

        return hasFatal ? EXIT_ERROR : EXIT_OK;
    }

    private static bool PrintGitCheck(string? gitVersion)
    {
        if (gitVersion is null)
        {
            Console.WriteLine("[失败] Git          : 未找到 git 命令，请先安装 Git 并加入 PATH");
            return true;
        }

        Console.WriteLine($"[正常] Git          : {gitVersion}");
        return false;
    }

    private static async Task<bool> PrintLocalConfigCheckAsync(CancellationToken cancellationToken)
    {
        LocalConfigStore configStore = new();
        if (!configStore.Exists)
        {
            Console.WriteLine($"[提示] 本机配置     : 尚未初始化（预期路径：{configStore.ConfigPath}），请运行 inver setup");
            return false;
        }

        LocalConfig? config = await configStore.LoadAsync(cancellationToken);
        if (config is null)
        {
            Console.WriteLine($"[失败] 本机配置     : 无法解析 {configStore.ConfigPath}");
            return true;
        }

        string modeLabel = config.Mode == VaultMode.Local
            ? "纯本地模式"
            : $"远端同步 ({config.VaultRemote ?? "未配置"})";
        Console.WriteLine($"[正常] 本机配置     : 设备={config.DeviceName} | 模式={modeLabel}");
        Console.WriteLine($"[正常] 开发根目录   : {config.DevRoot}（存在={Directory.Exists(config.DevRoot)}）");
        Console.WriteLine($"[正常] 基准库目录   : {config.VaultPath}（裸仓存在={Directory.Exists(new VaultPaths(config.VaultPath).BareRepoPath)}）");
        KeyStoreStatus keyStatus = new CrossPlatformKeyStore(config.VaultPath).GetStatus();
        Console.WriteLine($"[{(keyStatus.IsAvailable ? "正常" : "提醒")}] 密钥托管后端 : {keyStatus.BackendName} — {keyStatus.SecurityNote}");
        return false;
    }

    private async Task<int> RunSetupAsync(string[] args, CancellationToken cancellationToken)
    {
        string? devRoot = null;
        string? vaultPath = null;
        string? vaultRemote = null;
        string? deviceName = null;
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

        VaultRepository vault = new(config, _git, _repoInspector);
        await vault.InitializeVaultAsync(cancellationToken);
        await configStore.SaveAsync(config, cancellationToken);

        Console.WriteLine("[Inver] 初始化完成:");
        Console.WriteLine($"  配置文件   : {configStore.ConfigPath}");
        Console.WriteLine($"  设备标识   : {config.DeviceName} ({config.DeviceId})");
        Console.WriteLine($"  开发根目录 : {config.DevRoot}");
        Console.WriteLine($"  基准库路径 : {config.VaultPath}");
        Console.WriteLine($"  同步模式   : {(config.Mode == VaultMode.Local ? "纯本地保密模式" : $"远端同步 ({config.VaultRemote})")}");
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

        VaultRepository vault = new(config, _git, _repoInspector);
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
            Console.Error.WriteLine("用法: inver project <add|blank|clone> <path-or-id>");
            return EXIT_USAGE;
        }

        string subCommand = args[0].Trim().ToLowerInvariant();
        string target = args[1];

        LocalConfig config = await LoadRequiredConfigAsync(cancellationToken);
        VaultRepository vault = new(config, _git, _repoInspector);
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
                Console.WriteLine($"[Inver] 已创建工程上下文空白骨架: {manifest.RelPath}");
                Console.WriteLine($"  工作树路径 : {worktreePath}");
                Console.WriteLine($"  初始锚点   : [{manifest.Anchor?.Branch}] {manifest.Anchor?.ShortSha}");
                return EXIT_OK;
            }
            case "clone":
            {
                VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
                ManagedProjectEntry? entry = registry.FindById(target)
                    ?? registry.FindByRelativePath(RelativePathNormalizer.ToRelativePath(config.DevRoot, target));
                if (entry is null)
                {
                    throw new KeyNotFoundException($"注册表中未找到受管工程: {target}");
                }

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
        VaultRepository vault = new(config, _git, _repoInspector);
        await vault.InitializeVaultAsync(cancellationToken);

        IReadOnlyList<FourWayStatus> statuses;
        if (targetProject is not null)
        {
            VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
            ManagedProjectEntry? entry = registry.FindById(targetProject)
                ?? registry.FindByRelativePath(RelativePathNormalizer.ToRelativePath(config.DevRoot, targetProject));
            if (entry is null)
            {
                throw new KeyNotFoundException($"注册表中未找到受管工程: {targetProject}");
            }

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
            string badge = GetHealthBadge(status.Health);
            Console.WriteLine($"{badge} {status.Project.RelPath} ({status.Health})");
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

    private static async Task<LocalConfig> LoadRequiredConfigAsync(CancellationToken cancellationToken)
    {
        LocalConfigStore store = new();
        LocalConfig? config = await store.LoadAsync(cancellationToken);
        if (config is null)
        {
            throw new InvalidOperationException("尚未初始化本机配置，请先运行 `inver setup`。");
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

    private static string GetHealthBadge(SyncHealth health)
    {
        return health switch
        {
            SyncHealth.Aligned => "[✓]",
            SyncHealth.NeedPull => "[↓]",
            SyncHealth.NeedPush => "[↑]",
            SyncHealth.PendingInit => "[○]",
            SyncHealth.MissingLocalRepo => "[未克隆]",
            SyncHealth.ContextConflict or SyncHealth.RepoDiverged or SyncHealth.BothChanged or SyncHealth.DirtyConflict => "[⚡]",
            SyncHealth.AlertIntercepted or SyncHealth.MissingAnchor or SyncHealth.BranchMismatch or SyncHealth.InvalidRepo => "[!]",
            _ => "[?]",
        };
    }

    private static string GetAssemblyVersion()
    {
        Assembly assembly = typeof(CliDispatcher).Assembly;
        AssemblyInformationalVersionAttribute? infoAttr = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (infoAttr is not null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
        {
            return infoAttr.InformationalVersion.Split('+')[0];
        }

        Version? version = assembly.GetName().Version;
        return version is null ? "0.1.0" : version.ToString(3);
    }

    private static string? FindExecutableInPath(string commandName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        string[] extensions = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ".ps1"]
            : [string.Empty];

        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string dir in directories)
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir.Trim(), commandName + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
