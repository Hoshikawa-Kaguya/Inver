using System.Collections.ObjectModel;
using Inver.Agents;
using Inver.Core.Localization;
using Terminal.Gui.App;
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
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();

        using Dialog dialog = new()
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

        TextField inputField = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(2),
            Width = Dim.Fill(24),
        };

        Button sendButton = new()
        {
            X = Pos.AnchorEnd(22),
            Y = Pos.AnchorEnd(2),
            Text = _loc.GetString("tui.agent.send"),
            IsDefault = true,
        };

        Button closeButton = new()
        {
            X = Pos.AnchorEnd(11),
            Y = Pos.AnchorEnd(2),
            Text = _loc.GetString("tui.agent.close"),
        };

        void TriggerSend()
        {
            string reply = (inputField.Text ?? string.Empty).Trim();
            if (Volatile.Read(ref _turnInFlight) != 0 || string.IsNullOrEmpty(reply))
            {
                return;
            }

            inputField.Text = string.Empty;
            AppendTranscript(transcriptView, $"\n> {reply}\n\n");
            StartTurnInBackground(reply, transcriptView, sendButton, _sessionCts.Token);
        }

        sendButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            TriggerSend();
        };

        closeButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            _isClosed = true;
            _sessionCts.Cancel();
            _app.RequestStop(dialog);
        };

        dialog.Add(transcriptView, inputHint, inputField, sendButton, closeButton);

        AppendTranscript(
            transcriptView,
            _loc.Format("agent.session.starting", _runner.BinaryName, _request.Workflow) + "\n\n");

        StartInitialSessionInBackground(transcriptView, sendButton, _sessionCts.Token);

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
                    _session = await _runner.StartSessionAsync(_request, cancellationToken);
                    await StreamTurnAsync(_initialPrompt, transcriptView, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
                {
                    AppendTranscript(transcriptView, "\n" + _loc.Format("agent.session.error", ex.Message) + "\n");
                }
                finally
                {
                    Volatile.Write(ref _turnInFlight, 0);
                    if (!_isClosed)
                    {
                        _app.Invoke(() =>
                        {
                            if (!_isClosed)
                            {
                                sendButton.Enabled = true;
                            }
                        });
                    }
                }
            },
            cancellationToken);
    }

    private void StartTurnInBackground(
        string prompt,
        ListView transcriptView,
        Button sendButton,
        CancellationToken cancellationToken)
    {
        if (_session is null || Interlocked.CompareExchange(ref _turnInFlight, 1, 0) != 0)
        {
            return;
        }

        sendButton.Enabled = false;

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await StreamTurnAsync(prompt, transcriptView, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
                {
                    AppendTranscript(transcriptView, "\n" + _loc.Format("agent.session.error", ex.Message) + "\n");
                }
                finally
                {
                    Volatile.Write(ref _turnInFlight, 0);
                    if (!_isClosed)
                    {
                        _app.Invoke(() =>
                        {
                            if (!_isClosed)
                            {
                                sendButton.Enabled = true;
                            }
                        });
                    }
                }
            },
            cancellationToken);
    }

    private async Task StreamTurnAsync(
        string prompt,
        ListView transcriptView,
        CancellationToken cancellationToken)
    {
        if (_session is null)
        {
            return;
        }

        bool emittedDelta = false;
        bool emittedAssistantOutput = false;
        await foreach (AgentStreamEvent evt in _session.SendTurnAsync(prompt, cancellationToken))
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

        _app.Invoke(() =>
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
        });
    }

    private void CleanupSession()
    {
        try
        {
            _sessionCts?.Cancel();
            if (_session is not null)
            {
                _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _session = null;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
        {
        }
        finally
        {
            _sessionCts?.Dispose();
            _sessionCts = null;
        }
    }
}
