using System.Security.Cryptography;
using System.Text;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Git;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 加密凭据（Sealed Secret）CLI 子命令处理器。
/// </summary>
public sealed class SecretCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_ERROR = 1;
    private const int EXIT_USAGE = 2;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;

    /// <summary>
    /// 初始化凭据子命令处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    public SecretCommands(GitCommandRunner git, RepoInspector repoInspector)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(repoInspector);

        _git = git;
        _repoInspector = repoInspector;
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

        VaultRepository vault = new(config, _git, _repoInspector);
        await vault.InitializeVaultAsync(cancellationToken);
        CrossPlatformKeyStore keyStore = new(config.VaultPath);

        return sub switch
        {
            "init" => await RunInitEncryptionAsync(vault, keyStore, rest, cancellationToken),
            "unlock" => await RunUnlockAsync(vault, keyStore, rest, cancellationToken),
            "passwd" => await RunRotatePassphraseAsync(vault, keyStore, rest, cancellationToken),
            "list" => await RunListAsync(vault, rest, cancellationToken),
            "add" => await RunAddAsync(vault, keyStore, rest, cancellationToken),
            "rm" => await RunRemoveAsync(vault, rest, cancellationToken),
            _ => PrintUnknownSecretSubcommand(sub),
        };
    }

    private static int PrintUnknownSecretSubcommand(string sub)
    {
        Console.Error.WriteLine($"[Inver] 未知 secret 子命令: {sub}");
        PrintSecretUsage();
        return EXIT_USAGE;
    }

    private static void PrintSecretUsage()
    {
        Console.WriteLine("用法: inver secret <subcommand> [options]");
        Console.WriteLine("  init [--passphrase <pwd>]                               为基准库启用 E2EE 凭据加密并生成应急恢复密钥");
        Console.WriteLine("  unlock [--passphrase <pwd> | --recovery <key>]          在本机解锁主密钥并托管至系统密钥链");
        Console.WriteLine("  passwd [--new-passphrase <pwd>]                         轮换主口令（仅重加密 VDK，不改历史密文）");
        Console.WriteLine("  list <project>                                          列出受管工程的凭据索引与本地路径（不输出明文）");
        Console.WriteLine("  add <project> <name> (--file <path> | --value <text>)   加密并添加/更新单份工程凭据");
        Console.WriteLine("  rm <project> <name>                                     移除指定凭据的密文与本机明文");
    }

    private static async Task<int> RunInitEncryptionAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        string? passphrase = ReadOptionValue(args, "--passphrase");
        passphrase ??= ReadPassphraseFromConsole("请输入新的基准库主口令");

        VaultMeta currentMeta = await vault.LoadVaultMetaAsync(cancellationToken);
        if (currentMeta.EncryptionEnabled)
        {
            throw new InvalidOperationException("当前基准库已启用加密；如需修改口令请使用 `inver secret passwd`。");
        }

        VaultKeyCreationResult created = VaultKeyService.InitializeEncryption(currentMeta, passphrase);
        try
        {
            await keyStore.SaveVdkAsync(created.UpdatedMeta.VaultId, created.RawVdk, cancellationToken);
            await vault.SaveVaultMetaAsync(
                created.UpdatedMeta,
                "inver: 启用基准库 E2EE 凭据加密",
                pushMetaIfSynced: true,
                cancellationToken: cancellationToken);

            KeyStoreStatus storeStatus = keyStore.GetStatus();
            Console.WriteLine("[Inver] 基准库 E2EE 凭据加密已启用:");
            Console.WriteLine($"  密钥托管后端 : {storeStatus.BackendName}");
            Console.WriteLine($"  应急恢复密钥 : {created.RecoveryKey}");
            Console.WriteLine("  请妥善离线备份上方应急恢复密钥（仅展示这一次，用于遗忘主口令时恢复）。");
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(created.RawVdk);
        }
    }

    private static async Task<int> RunUnlockAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        if (!meta.EncryptionEnabled)
        {
            Console.WriteLine("[Inver] 当前基准库尚未启用凭据加密。");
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
            passphrase ??= ReadPassphraseFromConsole("请输入基准库主口令");
            vdk = VaultKeyService.UnlockWithPassphrase(meta, passphrase);
        }

        try
        {
            await keyStore.SaveVdkAsync(meta.VaultId, vdk, cancellationToken);
            KeyStoreStatus status = keyStore.GetStatus();
            Console.WriteLine($"[Inver] 主密钥已解锁并托管至: {status.BackendName}");
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private static async Task<int> RunRotatePassphraseAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore);
        byte[]? vdk = await manager.TryResolveUnlockedVdkAsync(meta, cancellationToken);
        if (vdk is null)
        {
            throw new InvalidOperationException("本机尚未解锁主密钥，请先运行 `inver secret unlock`。");
        }

        string? newPassphrase = ReadOptionValue(args, "--new-passphrase")
            ?? ReadPassphraseFromConsole("请输入新的主口令");

        try
        {
            VaultMeta rotated = VaultKeyService.RotatePassphrase(meta, vdk, newPassphrase);
            await vault.SaveVaultMetaAsync(
                rotated,
                "inver: 轮换基准库主口令",
                pushMetaIfSynced: true,
                cancellationToken: cancellationToken);
            Console.WriteLine("[Inver] 主口令已更新（所有历史凭据密文无需重写）。");
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private static async Task<int> RunListAsync(
        VaultRepository vault,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("用法: inver secret list <project>");
            return EXIT_USAGE;
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(args[0], cancellationToken);
        string worktreePath = vault.Paths.GetProjectWorktreePath(project.Id);
        IReadOnlyList<SecretDescriptor> list = ProjectSecretManager.ListSecrets(worktreePath);

        if (list.Count == 0)
        {
            Console.WriteLine($"工程 {project.RelPath} 尚无登记的加密凭据。");
            return EXIT_OK;
        }

        Console.WriteLine($"工程 {project.RelPath} 共登记 {list.Count} 份加密凭据（仅展示索引，不显示明文）:");
        foreach (SecretDescriptor item in list)
        {
            string localState = item.IsMaterializedLocally ? "已解密" : "未解密";
            Console.WriteLine($"  - {item.Name} ({item.CipherSizeBytes} B, {localState}) -> {item.LocalPlaintextPath}");
        }

        return EXIT_OK;
    }

    private static async Task<int> RunAddAsync(
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: inver secret add <project> <name> (--file <path> | --value <text>)");
            return EXIT_USAGE;
        }

        string projectTarget = args[0];
        string secretName = args[1];
        string? filePath = ReadOptionValue(args, "--file");
        string? inlineValue = ReadOptionValue(args, "--value");

        if (string.IsNullOrWhiteSpace(filePath) && inlineValue is null)
        {
            throw new ArgumentException("必须指定 --file <路径> 或 --value <明文值>。");
        }

        ManagedProjectEntry project = await vault.ResolveRegisteredProjectAsync(projectTarget, cancellationToken);
        string worktreePath = await vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        VaultMeta meta = await vault.LoadVaultMetaAsync(cancellationToken);
        ProjectSecretManager manager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore);
        byte[]? vdk = await manager.TryResolveUnlockedVdkAsync(meta, cancellationToken);
        if (vdk is null)
        {
            throw new InvalidOperationException("基准库未启用加密或本机尚未解锁主密钥（请先执行 `inver secret init` 或 `inver secret unlock`）。");
        }

        byte[] plaintext = !string.IsNullOrWhiteSpace(filePath)
            ? await File.ReadAllBytesAsync(filePath, cancellationToken)
            : Encoding.UTF8.GetBytes(inlineValue!); // SAFE: 上方已排除 filePath 与 inlineValue 同时为空。

        try
        {
            await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
                vault.Paths.VaultRoot,
                project.Id,
                cancellationToken: cancellationToken);

            SecretDescriptor descriptor = await ProjectSecretManager.AddOrUpdateAsync(
                worktreePath,
                project.Id,
                secretName,
                plaintext,
                vdk,
                cancellationToken);
            Console.WriteLine($"[Inver] 已加密保存凭据: {descriptor.Name}");
            Console.WriteLine($"  入库密文 : {descriptor.CipherRelativePath}");
            Console.WriteLine($"  本机路径 : {descriptor.LocalPlaintextPath}");
            Console.WriteLine("提示: 请在确认无误后执行 `inver push` 将密文同步至基准远端。");
            return EXIT_OK;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private static async Task<int> RunRemoveAsync(
        VaultRepository vault,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: inver secret rm <project> <name>");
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
            ? $"[Inver] 已移除凭据 {args[1]} 的密文与本机副本。"
            : $"[Inver] 未找到凭据: {args[1]}");
        return removed ? EXIT_OK : EXIT_ERROR;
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

    private static string ReadPassphraseFromConsole(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            string? piped = Console.ReadLine();
            if (string.IsNullOrEmpty(piped))
            {
                throw new InvalidOperationException("非交互模式下请通过 --passphrase 或 INVER_PASSPHRASE 提供主口令。");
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
