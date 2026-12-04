using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using Inver.Agents;
using Inver.Core.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// 承载无头 Agent 多轮流式对话的 Terminal.Gui v2 模态窗口，实时显示工具调用与助手回复并支持连续问答。
/// </summary>
public sealed class AgentSessionDialog : IDisposable
{
    private readonly IApplication _app;
    private readonly IAgentRunner _runner;
    private readonly AgentSessionRequest _request;
    private readonly string _initialPrompt;
    private readonly ILocalizationService _loc;
    private readonly List<string> _transcriptLines = [string.Empty];
    private readonly Lock _transcriptLock = new();

    private IAgentSession? _session;
    private CancellationTokenSource? _sessionCts;
    private int _turnInFlight;
    private int _uiFlushScheduled;
    private volatile bool _isClosed;

    /// <summary>
    /// 最近一次后台会话释放任务（供自动化测试确认异步清理完成，不阻塞 UI 线程）。
    /// </summary>
    internal Task LastCleanupTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 初始化无头 Agent 模态会话窗。
    /// </summary>
    /// <param name="app">当前 Terminal.Gui 应用实例。</param>
    /// <param name="runner">选定的无头 Agent 驱动器。</param>
    /// <param name="request">会话启动请求。</param>
    /// <param name="initialPrompt">首轮任务提示词。</param>
    /// <param name="localization">多语言服务。</param>
    public AgentSessionDialog(
        IApplication app,
        IAgentRunner runner,
        AgentSessionRequest request,
        string initialPrompt,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(localization);

        _app = app;
        _runner = runner;
        _request = request;
        _initialPrompt = initialPrompt;
        _loc = localization;
    }

    /// <summary>
    /// 以模态弹窗形式启动无头 Agent 会话并阻塞至用户关闭窗口。
    /// </summary>
    public void ShowModal()
    {
        _isClosed = false;
        CancellationTokenSource sessionCts = new();
        CancellationTokenSource? previousCts = Interlocked.Exchange(ref _sessionCts, sessionCts);
        previousCts?.Dispose();

        using SessionModalDialog dialog = new()
        {
            Title = _loc.Format("tui.agent.title", _runner.BinaryName, _request.Workflow),
            Width = Dim.Percent(90),
            Height = Dim.Percent(88),
        };

        ListView transcriptView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(4),
        };

        Label inputHint = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Width = Dim.Fill(),
            Text = _loc.GetString("tui.agent.input_hint"),
        };

        Button sendButton = new()
        {
            Y = Pos.AnchorEnd(2),
            Text = _loc.GetString("tui.agent.send"),
            Enabled = false,
        };

        Button closeButton = new()
        {
            Y = Pos.AnchorEnd(2),
            Text = _loc.GetString("tui.agent.close"),
        };

        TextField inputField = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(2),
            Width = Dim.Fill(Dim.Width(sendButton) + Dim.Width(closeButton) + 2),
        };
        sendButton.X = Pos.Right(inputField) + 1;
        closeButton.X = Pos.Right(sendButton) + 1;

        void TriggerSend()
        {
            string reply = (inputField.Text ?? string.Empty).Trim();
            if (Volatile.Read(ref _turnInFlight) != 0 || string.IsNullOrEmpty(reply))
            {
                return;
            }

            inputField.Text = string.Empty;
            // 在禁用发送按钮前将焦点安全归还到输入框，防止焦点滞留在已禁用按钮上导致键鼠交互异常。
            inputField.SetFocus();
            AppendTranscript(transcriptView, $"\n> {reply}\n\n");
            StartTurnInBackground(reply, transcriptView, sendButton, sessionCts.Token);
        }

        // 在输入框显式消费 Enter（Command.Accept）直接发送回复，绝不让 Accept 冒泡到 Dialog 误关闭会话窗。
        inputField.Accepting += (_, args) =>
        {
            args.Handled = true;
            TriggerSend();
        };

        transcriptView.Accepting += (_, args) =>
        {
            args.Handled = true;
        };

        sendButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            TriggerSend();
        };

        closeButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            _isClosed = true;
            sessionCts.Cancel();
            _app.RequestStop(dialog);
        };

        dialog.Add(transcriptView, inputHint, inputField, sendButton, closeButton);
        inputField.SetFocus();

        AppendTranscript(
            transcriptView,
            _loc.Format("agent.session.starting", _runner.BinaryName, _request.Workflow) + "\n\n");

        StartInitialSessionInBackground(transcriptView, sendButton, sessionCts.Token);

        _app.Run(dialog);
        _isClosed = true;
        CleanupSession();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CleanupSession();
    }

    private void StartInitialSessionInBackground(
        ListView transcriptView,
        Button sendButton,
        CancellationToken cancellationToken)
    {
        Volatile.Write(ref _turnInFlight, 1);
        _ = Task.Run(
            async () =>
            {
                try
                {
                    IAgentSession startedSession = await _runner
                        .StartSessionAsync(_request, cancellationToken)
                        .ConfigureAwait(false);
                    _session = startedSession;
                    if (_isClosed || cancellationToken.IsCancellationRequested)
                    {
                        IAgentSession? closedSession = Interlocked.Exchange(ref _session, null);
                        if (closedSession is not null)
                        {
                            await DisposeSessionSafelyAsync(closedSession).ConfigureAwait(false);
                        }

                        return;
                    }

                    await StreamTurnAsync(startedSession, _initialPrompt, transcriptView, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (IsHandledSessionException(ex))
                {
                    AppendTranscript(transcriptView, "\n" + _loc.Format("agent.session.error", ex.Message) + "\n");
                }
                finally
                {
                    Volatile.Write(ref _turnInFlight, 0);
                    TryInvokeOnUi(() =>
                    {
                        if (!_isClosed)
                        {
                            sendButton.Enabled = true;
                        }
                    });
                }
            },
            CancellationToken.None);
    }

    private void StartTurnInBackground(
        string prompt,
        ListView transcriptView,
        Button sendButton,
        CancellationToken cancellationToken)
    {
        IAgentSession? session = Volatile.Read(ref _session);
        if (session is null || Interlocked.CompareExchange(ref _turnInFlight, 1, 0) != 0)
        {
            return;
        }

        sendButton.Enabled = false;

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await StreamTurnAsync(session, prompt, transcriptView, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (IsHandledSessionException(ex))
                {
                    AppendTranscript(transcriptView, "\n" + _loc.Format("agent.session.error", ex.Message) + "\n");
                }
                finally
                {
                    Volatile.Write(ref _turnInFlight, 0);
                    TryInvokeOnUi(() =>
                    {
                        if (!_isClosed)
                        {
                            sendButton.Enabled = true;
                        }
                    });
                }
            },
            CancellationToken.None);
    }

    private async Task StreamTurnAsync(
        IAgentSession session,
        string prompt,
        ListView transcriptView,
        CancellationToken cancellationToken)
    {
        bool emittedDelta = false;
        bool emittedAssistantOutput = false;
        await foreach (AgentStreamEvent evt in session.SendTurnAsync(prompt, cancellationToken).ConfigureAwait(false))
        {
            switch (evt.Kind)
            {
                case AgentEventKind.SessionStarted:
                    AppendTranscript(transcriptView, _loc.Format("agent.session.started", evt.SessionId ?? "N/A") + "\n");
                    break;

                case AgentEventKind.ToolUse:
                    AppendTranscript(
                        transcriptView,
                        (emittedDelta ? "\n" : string.Empty) + _loc.Format("agent.session.tool", evt.ToolName ?? evt.Text) + "\n");
                    emittedDelta = false;
                    break;

                case AgentEventKind.AssistantTextDelta:
                    AppendTranscript(transcriptView, evt.Text);
                    emittedDelta = true;
                    emittedAssistantOutput = true;
                    break;

                case AgentEventKind.AssistantMessage:
                    if (!emittedDelta && !string.IsNullOrEmpty(evt.Text))
                    {
                        AppendTranscript(transcriptView, evt.Text + "\n");
                        emittedAssistantOutput = true;
                    }
                    else if (emittedDelta)
                    {
                        AppendTranscript(transcriptView, "\n");
                        emittedDelta = false;
                    }

                    break;

                case AgentEventKind.Error:
                    AppendTranscript(transcriptView, "\n" + _loc.Format("agent.session.error", evt.Text) + "\n");
                    emittedDelta = false;
                    break;

                case AgentEventKind.TurnCompleted:
                    if (emittedDelta)
                    {
                        AppendTranscript(transcriptView, "\n");
                        emittedDelta = false;
                    }
                    else if (!emittedAssistantOutput && !string.IsNullOrWhiteSpace(evt.Text))
                    {
                        AppendTranscript(transcriptView, evt.Text + "\n");
                    }

                    break;
            }
        }
    }

    // 按增量块追加行并合并同一帧内的高频 UI 刷新，避免每个流式 Token 都全量重切整篇对话。
    private void AppendTranscript(ListView transcriptView, string chunk)
    {
        if (_isClosed || string.IsNullOrEmpty(chunk))
        {
            return;
        }

        string normalized = chunk.Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] parts = normalized.Split('\n');

        lock (_transcriptLock)
        {
            _transcriptLines[^1] += parts[0];
            for (int index = 1; index < parts.Length; index++)
            {
                _transcriptLines.Add(parts[index]);
            }
        }

        if (Interlocked.Exchange(ref _uiFlushScheduled, 1) != 0)
        {
            return;
        }

        if (!TryInvokeOnUi(() =>
            {
                Interlocked.Exchange(ref _uiFlushScheduled, 0);
                if (_isClosed)
                {
                    return;
                }

                List<string> snapshot;
                lock (_transcriptLock)
                {
                    snapshot = [.. _transcriptLines];
                }

                transcriptView.SetSource(new ObservableCollection<string>(snapshot));
                transcriptView.MoveEnd(false);
            }))
        {
            Interlocked.Exchange(ref _uiFlushScheduled, 0);
        }
    }

    private bool TryInvokeOnUi(Action action)
    {
        if (_isClosed)
        {
            return false;
        }

        try
        {
            _app.Invoke(action);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void CleanupSession()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _sessionCts, null);
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        IAgentSession? session = Interlocked.Exchange(ref _session, null);
        if (session is null)
        {
            cts?.Dispose();
            return;
        }

        // 严禁在 Terminal.Gui 主线程（MainLoopSyncContext）上同步等待 DisposeAsync，
        // 否则异步释放续体回派到被阻塞的主循环必然死锁；交由线程池异步优雅关闭并回收子进程树。
        LastCleanupTask = Task.Run(async () =>
        {
            try
            {
                await DisposeSessionSafelyAsync(session).ConfigureAwait(false);
            }
            finally
            {
                cts?.Dispose();
            }
        });
    }

    private static async Task DisposeSessionSafelyAsync(IAgentSession session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or ObjectDisposedException or Win32Exception)
        {
        }
    }

    private static bool IsHandledSessionException(Exception ex) => ex is
        InvalidOperationException
        or IOException
        or ArgumentException
        or JsonException
        or ObjectDisposedException
        or Win32Exception;

    // 阻止子视图未消费的 Command.Accept（例如在日志列表或文本框按 Enter）冒泡到 Dialog 触发默认 RequestStop 关闭窗口；
    // 会话窗口仅允许通过「结束关闭」按钮或 Esc（Command.Quit）显式关闭。
    private sealed class SessionModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }
}
