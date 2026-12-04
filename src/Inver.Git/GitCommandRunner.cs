using System.Diagnostics;
using Inver.Core.Configuration;

namespace Inver.Git;

/// <summary>
/// 跨平台异步 Git 命令执行器，统一处理 UTF-8 编码、参数转义与非交互超时控制。
/// </summary>
public sealed class GitCommandRunner
{
    /// <summary>
    /// 默认本地 Git 命令执行超时时间（30 秒）。
    /// </summary>
    public const int DEFAULT_LOCAL_TIMEOUT_SECONDS = 30;

    /// <summary>
    /// 默认网络 Git 命令（fetch/push/clone）超时时间（120 秒）。
    /// </summary>
    public const int DEFAULT_NETWORK_TIMEOUT_SECONDS = 120;

    private const string GIT_EXECUTABLE_NAME = "git";

    private readonly string _gitExecutable;

    /// <summary>
    /// 初始化 Git 命令执行器。
    /// </summary>
    /// <param name="gitExecutable">可选的 Git 可执行文件路径；默认使用 PATH 中的 <c>git</c>。</param>
    public GitCommandRunner(string? gitExecutable = null)
    {
        _gitExecutable = string.IsNullOrWhiteSpace(gitExecutable)
            ? GIT_EXECUTABLE_NAME
            : gitExecutable.Trim();
    }

    /// <summary>
    /// 异步执行一条 Git 命令并完整捕获标准输出与标准错误。
    /// </summary>
    /// <param name="arguments">传给 git 的参数列表（不含全局编码前缀，由执行器自动追加）。</param>
    /// <param name="workingDirectory">可选的工作目录；为 <c>null</c> 时沿用当前进程目录。</param>
    /// <param name="standardInput">可选的写入标准输入的文本（如 <c>mktree</c> 管道输入）。</param>
    /// <param name="timeout">可选的超时时间；默认 30 秒。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>包含退出码与输出文本的命令结果。</returns>
    public async Task<GitCommandResult> RunAsync(
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        string? standardInput = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        ProcessStartInfo startInfo = new()
        {
            FileName = _gitExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true,
            StandardOutputEncoding = InverFileStore.Utf8NoBom,
            StandardErrorEncoding = InverFileStore.Utf8NoBom,
        };

        if (standardInput is not null)
        {
            startInfo.StandardInputEncoding = InverFileStore.Utf8NoBom;
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        // 禁用终端交互式凭据弹窗，避免无头或 TUI 后台探测进程永久挂起。
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["LC_ALL"] = "C";

        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.quotepath=false");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("i18n.logOutputEncoding=utf-8");

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = new()
        {
            StartInfo = startInfo,
        };

        try
        {
            if (!process.Start())
            {
                return new GitCommandResult
                {
                    ExitCode = -1,
                    StandardOutput = string.Empty,
                    StandardError = $"无法启动 git 进程: {_gitExecutable}",
                };
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return new GitCommandResult
            {
                ExitCode = -1,
                StandardOutput = string.Empty,
                StandardError = $"启动 git 失败（请确认已安装 Git 并加入 PATH）: {ex.Message}",
            };
        }

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(DEFAULT_LOCAL_TIMEOUT_SECONDS);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeoutCts.Token);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(timeoutCts.Token);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return new GitCommandResult
            {
                ExitCode = process.ExitCode,
                StandardOutput = stdout,
                StandardError = stderr,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            return new GitCommandResult
            {
                ExitCode = -1,
                StandardOutput = string.Empty,
                StandardError = $"git 命令执行超时（{effectiveTimeout.TotalSeconds:F0}s）: git {string.Join(' ', arguments)}",
            };
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }
    }

    /// <summary>
    /// 检测当前环境 Git 是否可用并返回版本文本。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功时返回版本字符串，否则返回 <c>null</c>。</returns>
    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        GitCommandResult result = await RunAsync(["--version"], cancellationToken: cancellationToken);
        return result.IsSuccess ? result.StandardOutput.Trim() : null;
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}

/// <summary>
/// 单次 Git 命令执行的退出码与捕获输出。
/// </summary>
public sealed class GitCommandResult
{
    /// <summary>
    /// 进程退出码（0 表示成功）。
    /// </summary>
    public int ExitCode { get; set; }

    /// <summary>
    /// 捕获的标准输出文本。
    /// </summary>
    public string StandardOutput { get; set; } = string.Empty;

    /// <summary>
    /// 捕获的标准错误文本。
    /// </summary>
    public string StandardError { get; set; } = string.Empty;

    /// <summary>
    /// 指示命令是否执行成功。
    /// </summary>
    public bool IsSuccess => ExitCode == 0;

    /// <summary>
    /// 校验命令必须成功，否则抛出携带完整错误输出的异常。
    /// </summary>
    /// <param name="operationDescription">当前操作说明。</param>
    public void EnsureSuccess(string operationDescription)
    {
        if (IsSuccess)
        {
            return;
        }

        string detail = string.IsNullOrWhiteSpace(StandardError)
            ? StandardOutput.Trim()
            : StandardError.Trim();
        throw new InvalidOperationException($"{operationDescription}失败（exit={ExitCode}）: {detail}");
    }
}
