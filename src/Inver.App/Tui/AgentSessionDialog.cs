using System.Collections.ObjectModel;
using System.Text;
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
    private readonly StringBuilder _transcript = new();
    private readonly Lock _transcriptLock = new();

    private IAgentSession? _session;
    private CancellationTokenSource? _sessionCts;
    private bool _turnInFlight;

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
            if (_turnInFlight || string.IsNullOrEmpty(reply))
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
            _sessionCts.Cancel();
            _app.RequestStop(dialog);
        };

        dialog.Add(transcriptView, inputHint, inputField, sendButton, closeButton);

        AppendTranscript(
            transcriptView,
            _loc.Format("agent.session.starting", _runner.BinaryName, _request.Workflow) + "\n\n");

        StartInitialSessionInBackground(transcriptView, sendButton, _sessionCts.Token);

        _app.Run(dialog);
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
        _turnInFlight = true;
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
                    _turnInFlight = false;
                    _app.Invoke(() => sendButton.Enabled = true);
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
        if (_session is null)
        {
            return;
        }

        _turnInFlight = true;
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
                    _turnInFlight = false;
                    _app.Invoke(() => sendButton.Enabled = true);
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
                    break;

                case AgentEventKind.AssistantMessage:
                    if (!emittedDelta && !string.IsNullOrEmpty(evt.Text))
                    {
                        AppendTranscript(transcriptView, evt.Text + "\n");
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
                    else if (!string.IsNullOrWhiteSpace(evt.Text))
                    {
                        AppendTranscript(transcriptView, evt.Text + "\n");
                    }

                    break;
            }
        }
    }

    private void AppendTranscript(ListView transcriptView, string chunk)
    {
        List<string> lines;
        lock (_transcriptLock)
        {
            _transcript.Append(chunk);
            lines = TuiDashboardFormatter.SplitLines(_transcript.ToString());
        }

        _app.Invoke(() =>
        {
            transcriptView.SetSource(new ObservableCollection<string>(lines));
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
