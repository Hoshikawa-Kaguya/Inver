using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Mcp;
using Inver.Security;

namespace Inver.App.Cli;

/// <summary>
/// 启动内置 stdio MCP Server 并按策略异步触发单实例 TUI 聚焦/拉起（<c>inver mcp</c>）。
/// </summary>
public sealed class McpCommand
{
    private const int EXIT_OK = 0;

    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _localization;

    /// <summary>
    /// 初始化 MCP 命令处理器。
    /// </summary>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    public McpCommand(
        GitCommandRunner git,
        RepoInspector repoInspector,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(repoInspector);

        _git = git;
        _repoInspector = repoInspector;
        _localization = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 运行 stdio MCP 服务端直至客户端关闭输入流。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, CancellationToken cancellationToken)
    {
        VaultRepository vault = new(config, _git, _repoInspector);
        await vault.InitializeVaultAsync(cancellationToken);

        CrossPlatformKeyStore keyStore = new(config.VaultPath);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore);
        SecretLeakScanner leakScanner = new();
        TuiIpcCoordinator tuiCoordinator = new(config.VaultPath);
        ContextToolService toolService = new(config, vault, leakScanner, secretHook, tuiCoordinator, _localization);

        // 异步触发单实例 TUI 检测与独立终端拉起，绝不阻塞或污染 MCP stdio 协议通道。
        _ = Task.Run(() => TryEnsureTuiOnMcpStartupAsync(config, vault, toolService, tuiCoordinator, cancellationToken), cancellationToken);

        StdioMcpServer server = new(toolService, Console.In, Console.Out, _localization);
        await server.RunAsync(cancellationToken);
        return EXIT_OK;
    }

    private static async Task TryEnsureTuiOnMcpStartupAsync(
        LocalConfig config,
        VaultRepository vault,
        ContextToolService toolService,
        TuiIpcCoordinator tuiCoordinator,
        CancellationToken cancellationToken)
    {
        try
        {
            string cwd = Directory.GetCurrentDirectory();
            ManagedProjectEntry? matched = await toolService.TryMatchProjectByPathAsync(cwd, cancellationToken);
            bool requiresAttention = false;

            if (matched is not null && config.AutoLaunchTui == AutoLaunchTuiMode.OnAttention)
            {
                FourWayStatus status = await vault.InspectFourWayStatusAsync(matched, fetchRemotes: false, cancellationToken);
                requiresAttention = status.Health != SyncHealth.Aligned || status.StaleEvidenceCount > 0;
            }

            string executablePath = ResolveInverExecutablePath();
            _ = await tuiCoordinator.EnsureTuiRunningAsync(
                config,
                matched?.Id,
                requiresAttention,
                executablePath,
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            // 启动期 TUI 协调失败不影响 MCP 协议服务运行。
        }
    }

    private static string ResolveInverExecutablePath()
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
