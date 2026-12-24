using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Paths;

namespace Inver.Mcp;

/// <summary>
/// 跨进程单实例 TUI 通信与自动拉起协调器：确保启动 Agent 时按策略自动打开 TUI，已打开时仅静默切焦点刷新，且关闭 TUI 绝不影响后台 MCP。
/// </summary>
public sealed class TuiIpcCoordinator
{
    /// <summary>
    /// 标识 Inver 自身拉起的无头子进程的环境变量名，用于防止套娃递归拉起 TUI。
    /// </summary>
    public const string HEADLESS_CHILD_ENV_VAR = "INVER_HEADLESS_CHILD";

    private const int CONNECT_TIMEOUT_MILLISECONDS = 250;
    private const int PIPE_HASH_HEX_LENGTH = 10;

    private readonly string _pipeName;
    private readonly Action<string, string?> _terminalLauncher;
    private readonly Func<bool> _desktopCapabilityProbe;
    private int _hasAutoLaunchedOnce;

    /// <summary>
    /// 初始化跨进程 TUI 协调器。
    /// </summary>
    /// <param name="vaultPath">本机基准库路径，用于派生本机唯一管道名。</param>
    /// <param name="terminalLauncher">可选的自定义终端拉起委托（便于单元测试隔离，默认调用平台桌面终端）。</param>
    /// <param name="desktopCapabilityProbe">可选的桌面终端能力探测委托（便于无头环境单元测试隔离，默认按当前平台与环境变量探测）。</param>
    public TuiIpcCoordinator(
        string vaultPath,
        Action<string, string?>? terminalLauncher = null,
        Func<bool>? desktopCapabilityProbe = null)
    {
        _pipeName = GetPipeName(vaultPath);
        _terminalLauncher = terminalLauncher ?? LaunchIndependentTerminalWindow;
        _desktopCapabilityProbe = desktopCapabilityProbe ?? HasDesktopTerminalCapability;
    }

    /// <summary>
    /// 当前协调器使用的跨平台本机 IPC 管道名。
    /// </summary>
    public string PipeName => _pipeName;

    /// <summary>
    /// 基于基准库绝对路径确定性地生成本机单实例 IPC 管道名。
    /// </summary>
    /// <param name="vaultPath">基准库路径。</param>
    /// <returns>管道名（Windows Named Pipe / Unix Domain Socket）。</returns>
    public static string GetPipeName(string vaultPath)
    {
        string normalized = RelativePathNormalizer.NormalizeRootPath(vaultPath).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"inver-tui-{Convert.ToHexStringLower(hash)[..PIPE_HASH_HEX_LENGTH]}";
    }

    /// <summary>
    /// 尝试向正在运行的 Inver TUI 实例发送轻量 IPC 消息；若 TUI 未运行则快速返回 <c>false</c>。
    /// </summary>
    /// <param name="message">要发送的消息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若成功送达运行中的 TUI 返回 <c>true</c>。</returns>
    public async Task<bool> TrySendAsync(TuiIpcMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        try
        {
            await using NamedPipeClientStream client = new(
                ".",
                _pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(CONNECT_TIMEOUT_MILLISECONDS, cancellationToken);
            string payload = JsonSerializer.Serialize(message, InverJsonOptions.Compact) + "\n";
            byte[] bytes = InverFileStore.Utf8NoBom.GetBytes(payload);
            await client.WriteAsync(bytes, cancellationToken);
            await client.FlushAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// 检测 Inver TUI 是否已运行：若在线则静默通知其切换焦点并刷新；若未运行且满足配置策略与环境护栏，则在独立终端窗口拉起一次。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="focusProjectId">可选要聚焦的受管工程 ID。</param>
    /// <param name="requiresAttention">当前工程是否存在待同步、冲突或同步告警（用于 <see cref="AutoLaunchTuiMode.OnAttention"/>）。</param>
    /// <param name="inverExecutablePath">Inver 可执行文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际采取的协调结果。</returns>
    public async Task<TuiEnsureOutcome> EnsureTuiRunningAsync(
        LocalConfig config,
        string? focusProjectId,
        bool requiresAttention,
        string inverExecutablePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.Equals(Environment.GetEnvironmentVariable(HEADLESS_CHILD_ENV_VAR), "1", StringComparison.Ordinal))
        {
            return TuiEnsureOutcome.SkippedHeadlessChild;
        }

        if (config.AutoLaunchTui == AutoLaunchTuiMode.Off)
        {
            return TuiEnsureOutcome.SkippedDisabled;
        }

        bool notifiedRunning = await TrySendAsync(
            new TuiIpcMessage
            {
                Command = "focus",
                ProjectId = focusProjectId,
                Refresh = true,
            },
            cancellationToken);

        if (notifiedRunning)
        {
            return TuiEnsureOutcome.FocusedExistingInstance;
        }

        if (config.AutoLaunchTui == AutoLaunchTuiMode.OnAttention && !requiresAttention)
        {
            return TuiEnsureOutcome.SkippedNoAttentionNeeded;
        }

        if (!_desktopCapabilityProbe())
        {
            return TuiEnsureOutcome.SkippedNoDesktopEnvironment;
        }

        // 单个 MCP 进程生命周期内至多自动拉起一次，避免用户手动关闭 TUI 后同一会话反复弹窗。
        if (Interlocked.Exchange(ref _hasAutoLaunchedOnce, 1) != 0)
        {
            return TuiEnsureOutcome.SkippedAlreadyLaunchedInSession;
        }

        _terminalLauncher(inverExecutablePath, focusProjectId);
        return TuiEnsureOutcome.LaunchedNewInstance;
    }

    /// <summary>
    /// 在上下文写入完成后异步通知在线的 TUI 刷新视图；TUI 关闭时静默忽略。
    /// </summary>
    /// <param name="projectId">发生更新的受管工程 ID。</param>
    public void NotifyRefreshInBackground(string? projectId)
    {
        _ = Task.Run(async () =>
        {
            _ = await TrySendAsync(new TuiIpcMessage
            {
                Command = "refresh",
                ProjectId = projectId,
                Refresh = true,
            });
        });
    }

    private static bool HasDesktopTerminalCapability()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
    }

    private static void LaunchIndependentTerminalWindow(string inverExecutablePath, string? focusProjectId)
    {
        string focusArgs = string.IsNullOrWhiteSpace(focusProjectId)
            ? string.Empty
            : $" --focus {focusProjectId}";

        try
        {
            if (OperatingSystem.IsWindows())
            {
                LaunchWindowsTerminal(inverExecutablePath, focusProjectId);
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                string escapedCmd = $"\"{inverExecutablePath}\"{focusArgs}".Replace("\"", "\\\"", StringComparison.Ordinal);
                StartDetached("osascript", ["-e", $"tell application \"Terminal\" to do script \"{escapedCmd}\""]);
                return;
            }

            if (OperatingSystem.IsLinux())
            {
                LaunchLinuxTerminal(inverExecutablePath, focusProjectId);
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 终端拉起属于体验增强，绝不允许因桌面环境差异影响后台 MCP 服务。
        }
    }

    private static void LaunchWindowsTerminal(string inverExecutablePath, string? focusProjectId)
    {
        List<string> wtArgs = ["new-tab", "--title", "Inver", inverExecutablePath];
        if (!string.IsNullOrWhiteSpace(focusProjectId))
        {
            wtArgs.Add("--focus");
            wtArgs.Add(focusProjectId);
        }

        if (StartDetached("wt.exe", wtArgs))
        {
            return;
        }

        List<string> cmdArgs = ["/c", "start", "Inver TUI", inverExecutablePath];
        if (!string.IsNullOrWhiteSpace(focusProjectId))
        {
            cmdArgs.Add("--focus");
            cmdArgs.Add(focusProjectId);
        }

        _ = StartDetached("cmd.exe", cmdArgs);
    }

    private static void LaunchLinuxTerminal(string inverExecutablePath, string? focusProjectId)
    {
        string[] linuxTerminals = ["x-terminal-emulator", "kitty", "wezterm", "gnome-terminal", "konsole", "xterm"];
        foreach (string terminal in linuxTerminals)
        {
            List<string> args = terminal switch
            {
                "gnome-terminal" => ["--", inverExecutablePath],
                "wezterm" => ["start", "--", inverExecutablePath],
                _ => ["-e", inverExecutablePath],
            };

            if (!string.IsNullOrWhiteSpace(focusProjectId))
            {
                args.Add("--focus");
                args.Add(focusProjectId);
            }

            if (StartDetached(terminal, args))
            {
                return;
            }
        }
    }

    private static bool StartDetached(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = false,
            };

            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using Process? process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }
}

/// <summary>
/// 运行在 Inver TUI 进程中的跨平台单实例 IPC 服务端，接收来自后台 MCP 进程的焦点切换与刷新通知。
/// </summary>
public sealed class TuiIpcServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Action<TuiIpcMessage> _onMessage;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenLoopTask;

    /// <summary>
    /// 初始化 TUI 本机 IPC 监听服务端。
    /// </summary>
    /// <param name="vaultPath">本机基准库路径。</param>
    /// <param name="onMessage">收到合法消息时的回调。</param>
    public TuiIpcServer(string vaultPath, Action<TuiIpcMessage> onMessage)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        _pipeName = TuiIpcCoordinator.GetPipeName(vaultPath);
        _onMessage = onMessage;
    }

    /// <summary>
    /// 启动后台管道监听循环。
    /// </summary>
    public void Start()
    {
        _listenLoopTask = Task.Run(() => ListenLoopAsync(_cts.Token), _cts.Token);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_listenLoopTask is not null)
        {
            try
            {
                await _listenLoopTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using NamedPipeServerStream server = new(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(cancellationToken);
                using StreamReader reader = new(server, InverFileStore.Utf8NoBom, leaveOpen: true);
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                TuiIpcMessage? message = JsonSerializer.Deserialize<TuiIpcMessage>(line, InverJsonOptions.Compact);
                if (message is not null)
                {
                    _onMessage(message);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // 单次客户端连接中断或畸形消息不中止服务端监听。
            }
        }
    }
}

/// <summary>
/// MCP 与 TUI 之间传递的轻量 IPC 指令。
/// </summary>
public sealed class TuiIpcMessage
{
    /// <summary>
    /// 指令名（如 <c>focus</c> 或 <c>refresh</c>）。
    /// </summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>
    /// 目标受管工程 ID（可选）。
    /// </summary>
    public string? ProjectId { get; set; }

    /// <summary>
    /// 指示 TUI 是否应立即刷新状态列表。
    /// </summary>
    public bool Refresh { get; set; }
}

/// <summary>
/// 调用 <see cref="TuiIpcCoordinator.EnsureTuiRunningAsync"/> 后的决策结果。
/// </summary>
public enum TuiEnsureOutcome
{
    /// <summary>
    /// 检测到已有运行中的 TUI 实例，已静默切焦点刷新，未重复拉起。
    /// </summary>
    FocusedExistingInstance,

    /// <summary>
    /// 未检测到运行中的 TUI，已在独立终端窗口拉起新实例。
    /// </summary>
    LaunchedNewInstance,

    /// <summary>
    /// 当前属于 Inver 自身拉起的无头子进程，已跳过以防套娃。
    /// </summary>
    SkippedHeadlessChild,

    /// <summary>
    /// 配置已禁用自动拉起。
    /// </summary>
    SkippedDisabled,

    /// <summary>
    /// 按需模式且当前工程无异常或待同步项，静默跳过。
    /// </summary>
    SkippedNoAttentionNeeded,

    /// <summary>
    /// 无桌面终端环境（如纯 SSH Linux 服务器），已跳过弹窗。
    /// </summary>
    SkippedNoDesktopEnvironment,

    /// <summary>
    /// 本次 MCP 进程生命周期已自动拉起过一次，不再重复打扰。
    /// </summary>
    SkippedAlreadyLaunchedInSession,
}
