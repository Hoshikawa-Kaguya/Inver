using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// 面向 Codex CLI（<c>codex exec --sandbox read-only --json</c> 与 <c>codex exec resume &lt;session_id&gt; --json</c>）的多轮无头会话实现。
/// </summary>
public sealed class CodexAgentSession : IAgentSession
{
    private readonly string _executablePath;
    private readonly string _workingDirectory;
    private readonly IReadOnlyList<string>? _customLeadingArguments;
    private bool _disposed;

    /// <summary>
    /// 初始化 Codex 无头会话。
    /// </summary>
    /// <param name="executablePath">Codex 可执行文件路径。</param>
    /// <param name="workingDirectory">工作目录。</param>
    /// <param name="initialSessionId">可选初始恢复线程 ID。</param>
    /// <param name="customLeadingArguments">可选自定义测试前置参数。</param>
    public CodexAgentSession(
        string executablePath,
        string workingDirectory,
        string? initialSessionId = null,
        IReadOnlyList<string>? customLeadingArguments = null)
    {
        _executablePath = executablePath;
        _workingDirectory = workingDirectory;
        SessionId = initialSessionId;
        _customLeadingArguments = customLeadingArguments;
    }

    /// <inheritdoc />
    public AgentKind Kind => AgentKind.Codex;

    /// <inheritdoc />
    public string? SessionId { get; private set; }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentStreamEvent> SendTurnAsync(
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            yield break;
        }

        List<string> args = BuildTurnArguments();
        ProcessStartInfo startInfo = AgentExecutableLocator.CreateStartInfo(_executablePath, args, _workingDirectory);
        startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        using Process proc = new()
        {
            StartInfo = startInfo,
        };
        if (!proc.Start())
        {
            throw new InvalidOperationException($"无法启动 Codex 无头进程: {_executablePath}");
        }

        try
        {
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

            // 通过 stdin 传入完整提示词，规避 Windows 命令行长度限制与复杂转义问题。
            await proc.StandardInput.WriteAsync(prompt.AsMemory(), cancellationToken).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            proc.StandardInput.Close();

            bool receivedFinal = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                IReadOnlyList<AgentStreamEvent> events = StreamJsonEventParser.ParseCodexJsonLine(line);
                foreach (AgentStreamEvent evt in events)
                {
                    if (!string.IsNullOrWhiteSpace(evt.SessionId))
                    {
                        SessionId = evt.SessionId;
                    }

                    yield return evt;
                    if (evt.IsFinalTurnEvent)
                    {
                        receivedFinal = true;
                    }
                }
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (!receivedFinal)
            {
                if (proc.ExitCode != 0)
                {
                    yield return new AgentStreamEvent
                    {
                        Kind = AgentEventKind.Error,
                        Text = string.IsNullOrWhiteSpace(stderr)
                            ? $"Codex process exited with code {proc.ExitCode}."
                            : stderr,
                        SessionId = SessionId,
                        IsFinalTurnEvent = true,
                    };
                }
                else
                {
                    yield return new AgentStreamEvent
                    {
                        Kind = AgentEventKind.TurnCompleted,
                        SessionId = SessionId,
                        IsFinalTurnEvent = true,
                    };
                }
            }
        }
        finally
        {
            TryKillProcess(proc);
        }
    }

    private static void TryKillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    private List<string> BuildTurnArguments()
    {
        List<string> args = [];
        if (_customLeadingArguments is not null)
        {
            args.AddRange(_customLeadingArguments);
        }

        if (string.IsNullOrWhiteSpace(SessionId))
        {
            args.Add("exec");
            args.Add("--sandbox");
            args.Add("read-only");
            args.Add("--skip-git-repo-check");
            args.Add("-c");
            args.Add("approval_policy=\"never\"");
            args.Add("--json");
            args.Add("-C");
            args.Add(_workingDirectory);
            args.Add("-");
            return args;
        }

        args.Add("exec");
        args.Add("resume");
        args.Add(SessionId);
        args.Add("--skip-git-repo-check");
        args.Add("-c");
        args.Add("approval_policy=\"never\"");
        args.Add("--json");
        args.Add("-");
        return args;
    }
}
