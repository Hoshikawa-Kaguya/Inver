using System.Security.Cryptography;
using System.Text;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Security;
using Inver.Git;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 加密凭据（Sealed Secret）CLI 子命令处理器（支持 <c>status</c>/<c>init</c>/<c>unlock</c>/<c>passwd</c>/<c>list</c>/<c>add</c>/<c>rm</c>/<c>materialize</c>）。
/// </summary>
public sealed class SecretCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化凭据子命令处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务。</param>
    public SecretCommands(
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
    /// 执行 <c>inver secret</c> 子命令。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="args">子命令参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            PrintSecretUsage();
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        VaultRepository vault = new(config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);
        CrossPlatformKeyStore keyStore = new(config.VaultPath, localization: _loc);

        return sub switch
        {
            "status" => await RunStatusAsync(vault, keyStore, rest, cancellationToken),
            "init" => await RunInitEncryptionAsync(vault, keyStore, rest, cancellationToken),
            "unlock" => await RunUnlockAsync(vault, keyStore, rest, cancellationToken),
            "passwd" => await RunRotatePassphraseAsync(vault, keyStore, rest, cancellationToken),
            "list" or "ls" => await RunListAsync(vault, rest, cancellationToken),
            "add" => await RunAddAsync(config, vault, keyStore, rest, cancellationToken),
            "rm" or "remove" => await RunRemoveAsync(vault, rest, cancellationToken),
            "materialize" or "decrypt" => await RunMaterializeAsync(vault, keyStore, rest, cancellationToken),
            "--help" or "-h" or "help" => PrintUsageAndReturnOk(),
            _ => PrintUnknownSecretSubcommand(sub),
        };
    }

    private int PrintUsageAndReturnOk()
    {
        PrintSecretUsage();
        return EXIT_OK;
    }

    private int PrintUnknownSecretSubcommand(string sub)
    {
        Console.Error.WriteLine(_loc.Format("secret.cli.unknown_sub", sub));
        PrintSecretUsage();
        return EXIT_USAGE;
    }

    private void PrintSecretUsage()
    {
        Console.WriteLine(_loc.GetString("secret.cli.usage"));
    }

    private async Task<int> RunStatusAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        KeyStoreStatus storeStatus = keyStore.GetStatus();
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);

        bool unlocked = false;
        if (meta.EncryptionEnabled)
        {
            byte[]? vdk = await manager.TryResolveUnlockedVdkAsync(meta, cancellationToken);
            if (vdk is not null)
            {
                unlocked = true;
                CryptographicOperations.ZeroMemory(vdk);
            }
        }

        string encLabel = meta.EncryptionEnabled
            ? _loc.GetString("secret.state.enabled")
            : _loc.GetString("secret.state.disabled");
        string lockLabel = !meta.EncryptionEnabled
            ? _loc.GetString("secret.state.not_applicable")
            : (unlocked ? _loc.GetString("secret.state.unlocked") : _loc.GetString("secret.state.locked"));

        Console.WriteLine(_loc.GetString("secret.cli.status_header"));
        Console.WriteLine(_loc.Format("secret.cli.status_backend", storeStatus.BackendName, storeStatus.SecurityNote));
        Console.WriteLine(_loc.Format("secret.cli.status_vault", encLabel, lockLabel));

        if (args.Length >= 1)
        {
            ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken);
            string wt = vault.Paths.GetProjectWorktreePath(project.Id);
            IReadOnlyList<SecretDescriptor> list = ProjectSecretManager.ListSecrets(wt);
            int materializedCount = list.Count(item => item.IsMaterializedLocally);
            Console.WriteLine(_loc.Format("secret.cli.status_project", project.RelPath, list.Count, materializedCount));
        }

        return EXIT_OK;
    }

    private async Task<int> RunInitEncryptionAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        string? passphrase = ReadOptionValue(args, "--passphrase");
        passphrase ??= ReadPassphraseFromConsole(_loc.GetString("secret.cli.prompt_new_passphrase"));

        VaultMeta currentMeta = await vault.LoadVaultMetaAsync(cancellationToken);
        if (currentMeta.EncryptionEnabled)
        {
            throw new InvalidOperationException(_loc.GetString("secret.cli.already_enabled"));
        }

        VaultKeyCreationResult created = VaultKeyService.InitializeEncryption(currentMeta, passphrase);
        try
        {
            await keyStore.SaveVdkAsync(created.UpdatedMeta.VaultId, created.RawVdk, cancellationToken);
            await vault.SaveVaultMetaAsync(
                created.UpdatedMeta,
                "inver: enable Vault E2EE secret encryption",
                pushMetaIfSynced: true,
                cancellationToken: cancellationToken);

            KeyStoreStatus storeStatus = keyStore.GetStatus();
            Console.WriteLine(_loc.GetString("secret.cli.init_done"));
            Console.WriteLine(_loc.Format("secret.cli.init_backend", storeStatus.BackendName));
            Console.WriteLine(_loc.Format("secret.cli.init_recovery", created.RecoveryKey));
            Console.WriteLine(_loc.GetString("secret.cli.init_recovery_warning"));
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(created.RawVdk);
        }
    }

    private async Task<int> RunUnlockAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        if (!meta.EncryptionEnabled)
        {
            Console.WriteLine(_loc.GetString("secret.cli.not_enabled"));
            return EXIT_OK;
        }

        string? recovery = ReadOptionValue(args, "--recovery");
        string? passphrase = ReadOptionValue(args, "--passphrase");

        byte[] vdk;
        if (!string.IsNullOrWhiteSpace(recovery))
        {
            vdk = VaultKeyService.UnlockWithRecoveryKey(meta, recovery);
        }
        else
        {
            passphrase ??= Environment.GetEnvironmentVariable(CrossPlatformKeyStore.PASSPHRASE_ENV_VAR);
            passphrase ??= ReadPassphraseFromConsole(_loc.GetString("secret.cli.prompt_passphrase"));
            vdk = VaultKeyService.UnlockWithPassphrase(meta, passphrase);
        }

        try
        {
            await keyStore.SaveVdkAsync(meta.VaultId, vdk, cancellationToken);
            KeyStoreStatus status = keyStore.GetStatus();
            Console.WriteLine(_loc.Format("secret.cli.unlock_done", status.BackendName));
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private async Task<int> RunRotatePassphraseAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        byte[]? vdk = await manager.TryResolveUnlockedVdkAsync(meta, cancellationToken);
        if (vdk is null)
        {
            throw new InvalidOperationException(_loc.GetString("secret.cli.unlock_required"));
        }

        string? newPassphrase = ReadOptionValue(args, "--new-passphrase")
            ?? ReadPassphraseFromConsole(_loc.GetString("secret.cli.prompt_rotate_passphrase"));

        try
        {
            VaultMeta rotated = VaultKeyService.RotatePassphrase(meta, vdk, newPassphrase);
            await vault.SaveVaultMetaAsync(
                rotated,
                "inver: rotate Vault master passphrase",
                pushMetaIfSynced: true,
                cancellationToken: cancellationToken);
            Console.WriteLine(_loc.GetString("secret.cli.passwd_done"));
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private async Task<int> RunListAsync(
        VaultRepository vault,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine(_loc.GetString("secret.cli.list_usage"));
            return EXIT_USAGE;
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken);
        string worktreePath = vault.Paths.GetProjectWorktreePath(project.Id);
        IReadOnlyList<SecretDescriptor> list = ProjectSecretManager.ListSecrets(worktreePath);

        if (list.Count == 0)
        {
            Console.WriteLine(_loc.Format("secret.cli.list_empty", project.RelPath));
            return EXIT_OK;
        }

        Console.WriteLine(_loc.Format("secret.cli.list_header", project.RelPath, list.Count));
        foreach (SecretDescriptor item in list)
        {
            string localState = item.IsMaterializedLocally
                ? _loc.GetString("secret.state.materialized")
                : _loc.GetString("secret.state.not_materialized");
            Console.WriteLine($"  - {item.Name} ({item.CipherSizeBytes} B, {localState}) -> {item.LocalPlaintextPath}");
        }

        return EXIT_OK;
    }

    private async Task<int> RunAddAsync(
        LocalConfig config,
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(_loc.GetString("secret.cli.add_usage"));
            return EXIT_USAGE;
        }

        string projectTarget = args[0];
        string secretName = args[1];
        string? filePath = ReadOptionValue(args, "--file");
        string? inlineValue = ReadOptionValue(args, "--value");

        if (string.IsNullOrWhiteSpace(filePath) && inlineValue is null)
        {
            throw new ArgumentException(_loc.GetString("secret.cli.add_missing_source"));
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);
        string worktreePath = await vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        byte[]? vdk = await manager.TryResolveUnlockedVdkAsync(meta, cancellationToken);
        if (vdk is null)
        {
            throw new InvalidOperationException(_loc.GetString("secret.cli.init_or_unlock_required"));
        }

        bool isFromFile = !string.IsNullOrWhiteSpace(filePath);
        if (isFromFile)
        {
            Console.WriteLine(_loc.Format("secret.cli.add_whole_file_notice", Path.GetFullPath(filePath!))); // SAFE: isFromFile 已确保非空。
        }

        byte[] plaintext = isFromFile
            ? await File.ReadAllBytesAsync(filePath!, cancellationToken) // SAFE: isFromFile 已确保非空。
            : Encoding.UTF8.GetBytes(inlineValue!); // SAFE: 上方已排除 filePath 与 inlineValue 同时为空。

        bool skipWatchPrompt = args.Contains("--yes", StringComparer.Ordinal)
            || args.Contains("-y", StringComparer.Ordinal)
            || args.Contains("--watch-all", StringComparer.Ordinal);

        string? plaintextForCandidates = plaintext.AsSpan().IndexOf((byte)0) >= 0
            ? null
            : Encoding.UTF8.GetString(plaintext);
        IReadOnlyList<SecretLeakCandidate> candidates = plaintextForCandidates is not null
            ? ProjectSecretManager.InspectSecretCandidates(plaintextForCandidates)
            : [];

        try
        {
            SecretDescriptor descriptor;
            await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(
                vault.Paths.VaultRoot,
                project.Id,
                cancellationToken: cancellationToken))
            {
                descriptor = await ProjectSecretManager.AddOrUpdateAsync(
                    worktreePath,
                    project.Id,
                    secretName,
                    plaintext,
                    vdk,
                    cancellationToken);
            }

            Console.WriteLine(_loc.Format("secret.cli.add_done", descriptor.Name));
            Console.WriteLine(_loc.Format("secret.cli.add_cipher_path", descriptor.CipherRelativePath));
            Console.WriteLine(_loc.Format("secret.cli.add_plain_path", descriptor.LocalPlaintextPath));

            // 交互模式下，无论是单行还是多行凭据，均询问开发者确认防泄漏监控项（默认全部监控，绝不静默丢弃）。
            if (candidates.Count > 0 && !skipWatchPrompt && !Console.IsInputRedirected)
            {
                await PromptCliWatchSelectionAsync(
                    config,
                    vault,
                    project,
                    descriptor.Name,
                    candidates,
                    cancellationToken);
            }

            Console.WriteLine(_loc.GetString("secret.cli.add_push_hint"));
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private async Task PromptCliWatchSelectionAsync(
        LocalConfig config,
        VaultRepository vault,
        ManagedProjectEntry project,
        string secretName,
        IReadOnlyList<SecretLeakCandidate> candidates,
        CancellationToken cancellationToken)
    {
        Console.WriteLine();
        Console.WriteLine(_loc.Format("secret.cli.watch_confirm_header", secretName, candidates.Count));
        for (int index = 0; index < candidates.Count; index++)
        {
            SecretLeakCandidate c = candidates[index];
            string keySuffix = string.IsNullOrWhiteSpace(c.KeyName) ? string.Empty : $" ({c.KeyName})";
            Console.WriteLine($"  [{index + 1}] L{c.LineNumber}{keySuffix}  {c.MaskedPreview}");
        }

        Console.Write(_loc.GetString("secret.cli.watch_confirm_prompt"));
        string? raw = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        List<SecretLeakCandidate> excluded = [];
        string[] parts = raw.Split([',', ' ', '，', ';'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (int.TryParse(part.Trim(), out int oneBased) && oneBased >= 1 && oneBased <= candidates.Count)
            {
                excluded.Add(candidates[oneBased - 1]);
            }
        }

        if (excluded.Count == 0)
        {
            return;
        }

        SyncEngine engine = new(config, _git, vault, _repoInspector, localization: _loc);
        _ = await engine.UpdateSecretWatchExclusionsAsync(
            project.Id,
            secretName,
            [.. candidates.Select(c => c.MatchSha256)],
            excluded,
            cancellationToken);
        Console.WriteLine(_loc.Format("secret.cli.watch_confirm_excluded", excluded.Count));
    }

    private async Task<int> RunRemoveAsync(
        VaultRepository vault,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(_loc.GetString("secret.cli.rm_usage"));
            return EXIT_USAGE;
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken);
        string worktreePath = vault.Paths.GetProjectWorktreePath(project.Id);
        bool removed;
        await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(
            vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken))
        {
            removed = ProjectSecretManager.Remove(worktreePath, args[1]);
        }

        Console.WriteLine(removed
            ? _loc.Format("secret.cli.rm_done", args[1])
            : _loc.Format("secret.cli.rm_not_found", args[1]));
        return removed ? EXIT_OK : EXIT_ERROR;
    }

    private async Task<int> RunMaterializeAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        List<ManagedProjectEntry> targets = [];

        if (args.Length >= 1)
        {
            targets.Add(await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken));
        }
        else
        {
            VaultRegistry registry = await vault.LoadRegistryAsync(cancellationToken);
            targets.AddRange(registry.Projects.Where(p => !p.Archived && p.Initialized));
        }

        if (targets.Count == 0)
        {
            Console.WriteLine(_loc.GetString("secret.cli.materialize_no_projects"));
            return EXIT_OK;
        }

        bool anyLocked = false;
        foreach (ManagedProjectEntry project in targets)
        {
            string worktreePath = vault.Paths.GetProjectWorktreePath(project.Id);
            if (!Directory.Exists(worktreePath))
            {
                continue;
            }

            SecretSyncHookResult hookResult = await manager.MaterializeSecretsAsync(worktreePath, project.Id, cancellationToken);
            if (hookResult.Locked)
            {
                anyLocked = true;
                Console.Error.WriteLine($"[{project.RelPath}] {hookResult.Message}");
            }
            else if (hookResult.Executed)
            {
                Console.WriteLine($"[{project.RelPath}] {hookResult.Message}");
            }
            else
            {
                Console.WriteLine(_loc.Format("secret.cli.materialize_none", project.RelPath));
            }
        }

        return anyLocked ? EXIT_ERROR : EXIT_OK;
    }

    private static string? ReadOptionValue(string[] args, string optionName)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], optionName, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private string ReadPassphraseFromConsole(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            string? piped = Console.ReadLine();
            if (string.IsNullOrEmpty(piped))
            {
                throw new InvalidOperationException(_loc.GetString("secret.cli.noninteractive_passphrase_required"));
            }

            return piped;
        }

        Console.Write($"{prompt}: ");
        StringBuilder buffer = new();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }

        return buffer.ToString();
    }
}
