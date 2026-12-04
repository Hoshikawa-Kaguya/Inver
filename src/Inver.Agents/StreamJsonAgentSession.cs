using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// 基于单进程双向 NDJSON（<c>--input-format stream-json --output-format stream-json</c>）的多轮无头会话引擎，供 Antigravity 与 Claude Code 共享复用。
/// </summary>
public sealed class StreamJsonAgentSession : IAgentSession
{
    private readonly string _executablePath;
    private readonly string _workingDirectory;
    private readonly Func<string?, IReadOnlyList<string>> _argumentBuilder;
    private readonly StringBuilder _stderrBuffer = new();
    private readonly Lock _stderrLock = new();

    private Process? _process;
    private Task? _stderrDrainTask;
    private bool _disposed;

    /// <summary>
    /// 初始化双向 NDJSON 多轮无头会话。
    /// </summary>
    /// <param name="kind">Agent 类型。</param>
    /// <param name="executablePath">可执行文件路径。</param>
    /// <param name="workingDirectory">工作目录。</param>
    /// <param name="argumentBuilder">按可选 <c>resumeSessionId</c> 构造 CLI 参数的委托。</param>
    /// <param name="initialSessionId">可选初始恢复会话 ID。</param>
    public StreamJsonAgentSession(
        AgentKind kind,
        string executablePath,
        string workingDirectory,
        Func<string?, IReadOnlyList<string>> argumentBuilder,
        string? initialSessionId = null)
    {
        Kind = kind;
        _executablePath = executablePath;
        _workingDirectory = workingDirectory;
        _argumentBuilder = argumentBuilder;
        SessionId = initialSessionId;
    }

    /// <inheritdoc />
    public AgentKind Kind { get; }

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

        EnsureProcessStarted();
        Process proc = _process!; // SAFE: EnsureProcessStarted 刚保证 _process 非空且运行中。

        string userEnvelope = BuildUserTurnJson(Kind, prompt);
        await proc.StandardInput.WriteLineAsync(userEnvelope.AsMemory(), cancellationToken).ConfigureAwait(false);
        await proc.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

        bool receivedFinal = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await proc.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            IReadOnlyList<AgentStreamEvent> parsedEvents = StreamJsonEventParser.ParseStreamJsonLine(line);
            foreach (AgentStreamEvent evt in parsedEvents)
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

            if (receivedFinal)
            {
                break;
            }
        }

        if (!receivedFinal)
        {
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (_stderrDrainTask is not null)
            {
                await _stderrDrainTask.ConfigureAwait(false);
            }

            string stderrText = TakeBufferedStderr();
            if (proc.ExitCode != 0)
            {
                yield return new AgentStreamEvent
                {
                    Kind = AgentEventKind.Error,
                    Text = string.IsNullOrWhiteSpace(stderrText)
                        ? $"Agent process exited with code {proc.ExitCode}."
                        : stderrText,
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

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Process? proc = Interlocked.Exchange(ref _process, null);
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                // 若此时后台轮次仍在写入 stdin，Close 可能抛出 InvalidOperationException；必须独立捕获，避免跳过后续 Kill 导致子进程残留。
                TryCloseStandardInput(proc);

                using CancellationTokenSource gracefulCts = new(TimeSpan.FromSeconds(2));
                try
                {
                    await proc.WaitForExitAsync(gracefulCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKillProcess(proc);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            TryKillProcess(proc);
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static void TryCloseStandardInput(Process proc)
    {
        try
        {
            proc.StandardInput.Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
        }
    }

    private void EnsureProcessStarted()
    {
        if (_process is not null && !_process.HasExited)
        {
            return;
        }

        _process?.Dispose();
        IReadOnlyList<string> args = _argumentBuilder(SessionId);
        ProcessStartInfo startInfo = AgentExecutableLocator.CreateStartInfo(_executablePath, args, _workingDirectory);
        startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        Process proc = new()
        {
            StartInfo = startInfo,
        };
        if (!proc.Start())
        {
            throw new InvalidOperationException($"无法启动无头 Agent 进程: {_executablePath}");
        }

        _process = proc;
        _stderrDrainTask = DrainStderrAsync(proc.StandardError);
    }

    private async Task DrainStderrAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
            {
                lock (_stderrLock)
                {
                    if (_stderrBuffer.Length > 0)
                    {
                        _stderrBuffer.Append('\n');
                    }

                    _stderrBuffer.Append(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private string TakeBufferedStderr()
    {
        lock (_stderrLock)
        {
            string text = _stderrBuffer.ToString().Trim();
            _stderrBuffer.Clear();
            return text;
        }
    }

    private static string BuildUserTurnJson(AgentKind kind, string prompt)
    {
        if (kind == AgentKind.Antigravity)
        {
            return JsonSerializer.Serialize(
                new
                {
                    @event = "user",
                    message = new
                    {
                        content = prompt,
                    },
                },
                InverJsonOptions.Compact);
        }

        return JsonSerializer.Serialize(
            new
            {
                type = "user",
                message = new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            text = prompt,
                        },
                    },
                },
            },
            InverJsonOptions.Compact);
    }
}
