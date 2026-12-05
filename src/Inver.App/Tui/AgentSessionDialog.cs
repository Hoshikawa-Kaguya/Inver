using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Inver.Agents;
using Inver.Core.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// 承载无头 Agent 多轮流式对话的 Terminal.Gui v2 模态窗口：支持深色主题、CJK 友好 Markdown 渲染、
/// 自动换行（禁用横向滚动）、类 Claude Code 工作态 Spinner 以及支持 Shift+Enter / Ctrl+Enter / Ctrl+J 换行的多行输入区。
/// </summary>
public sealed class AgentSessionDialog : IDisposable
{
    private const int INPUT_AREA_HEIGHT = 4;
    private const int STREAM_FLUSH_INTERVAL_MS = 80;
    private const int WORKING_TICK_INTERVAL_MS = 250;

    private static readonly KeyCode WindowsCtrlEnterCode = KeyCode.CtrlMask | (KeyCode)'\n';

    private readonly IApplication _app;
    private readonly IAgentRunner _runner;
    private readonly AgentSessionRequest _request;
    private readonly string _initialPrompt;
    private readonly ILocalizationService _loc;
    private readonly StringBuilder _markdownBuffer = new();
    private readonly Lock _transcriptLock = new();

    private IAgentSession? _session;
    private CancellationTokenSource? _sessionCts;
    private int _turnInFlight;
    private int _markdownDirty;
    private volatile bool _isClosed;
    private volatile bool _followOutput = true;
    private string _workingStatusText = string.Empty;
    private Stopwatch? _turnStopwatch;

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
    /// 判断按键是否为多行输入框中的换行组合键（<c>Shift+Enter</c> / <c>Ctrl+Enter</c> / Windows <c>Ctrl+\n</c> / <c>Ctrl+J</c>）。
    /// </summary>
    /// <param name="key">按键事件对象。</param>
    /// <returns>若应插入换行则返回 <c>true</c>。</returns>
    internal static bool IsNewLineKey(Key key) =>
        key == Key.Enter.WithShift
        || key == Key.Enter.WithCtrl
        || key.KeyCode == WindowsCtrlEnterCode
        || key == Key.J.WithCtrl;

    /// <summary>
    /// 判断按键是否为多行输入框中的发送键（无修饰键的裸 <c>Enter</c>）。
    /// </summary>
    /// <param name="key">按键事件对象。</param>
    /// <returns>若应发送消息则返回 <c>true</c>。</returns>
    internal static bool IsSendKey(Key key) => key.KeyCode == KeyCode.Enter;

    /// <summary>
    /// 按当前多语言配置返回业务工作流的可读名称。
    /// </summary>
    /// <param name="workflow">工作流枚举值。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>本地化工作流显示名。</returns>
    internal static string FormatWorkflowName(AgentWorkflowKind workflow, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);
        string key = workflow switch
        {
            AgentWorkflowKind.InitFull => "agent.workflow.init_full",
            AgentWorkflowKind.InitLightweight => "agent.workflow.init_lightweight",
            AgentWorkflowKind.ImportReorganize => "agent.workflow.import_reorganize",
            AgentWorkflowKind.ContextConflictMerge => "agent.workflow.context_conflict_merge",
            AgentWorkflowKind.CodeConflictDiagnose => "agent.workflow.code_conflict_diagnose",
            _ => "agent.workflow.init_full",
        };
        return loc.GetString(key);
    }

    /// <summary>
    /// 确保多行自动换行 <see cref="TextView"/> 在键入、粘贴、自动换行或移动光标时始终将光标所在行保持在可视视口内，
    /// 避免 Terminal.Gui 2.6.0 <c>WordWrap</c> 重排时视口滞后或回弹到顶部，同时不干扰鼠标滚轮自由回看历史输入行。
    /// </summary>
    /// <param name="textView">可编辑多行输入视图。</param>
#pragma warning disable CS0618
    internal static void AttachMultilineCursorFollow(TextView textView)
#pragma warning restore CS0618
    {
        ArgumentNullException.ThrowIfNull(textView);

        bool adjusting = false;
        bool pendingFollow = false;

        void EnsureCursorVisible(bool clearPending)
        {
            if (adjusting)
            {
                return;
            }

            adjusting = true;
            try
            {
                int viewportHeight = Math.Max(1, textView.Viewport.Height);
                int contentWidth = Math.Max(textView.GetContentSize().Width, textView.Viewport.Width);
                int totalLines = textView.Lines > 0
                    ? textView.Lines
                    : Math.Max(1, textView.GetContentSize().Height);

                // 当 WordWrap 增减折行而 ContentSize 尚未刷新时先同步高度，防止 Viewport.Y 被旧高度截断或残留空白滚动区。
                if (textView.GetContentSize().Height != totalLines)
                {
                    textView.SetContentSize(new Size(contentWidth, totalLines));
                }

                int maxScrollY = Math.Max(0, totalLines - viewportHeight);
                int cursorRow = Math.Clamp(textView.CurrentRow, 0, Math.Max(0, totalLines - 1));
                int currentY = textView.Viewport.Y;
                int targetY = currentY;

                if (cursorRow < currentY)
                {
                    targetY = cursorRow;
                }
                else if (cursorRow >= currentY + viewportHeight)
                {
                    targetY = cursorRow - viewportHeight + 1;
                }

                targetY = Math.Clamp(targetY, 0, maxScrollY);
                if (textView.Viewport.Y != targetY)
                {
                    textView.Viewport = textView.Viewport with { Y = targetY };
                }

                if (textView.VerticalScrollBar.Value != textView.Viewport.Y)
                {
                    textView.VerticalScrollBar.Value = textView.Viewport.Y;
                }

                if (clearPending)
                {
                    pendingFollow = false;
                }
            }
            finally
            {
                adjusting = false;
            }
        }

        void RequestFollow()
        {
            pendingFollow = true;
            EnsureCursorVisible(clearPending: false);
        }

        textView.ContentsChanged += (_, _) => RequestFollow();
        textView.UnwrappedCursorPositionChanged += (_, _) => RequestFollow();
        textView.ContentSizeChanged += (_, _) =>
        {
            if (pendingFollow)
            {
                EnsureCursorVisible(clearPending: false);
            }
        };
        textView.DrawingContent += (_, _) =>
        {
            if (pendingFollow)
            {
                EnsureCursorVisible(clearPending: true);
            }
        };
    }

    /// <summary>
    /// 计算 Markdown 视图当前可滚动的最大纵向偏移量（同时兼容内容高度与行数统计）。
    /// </summary>
    /// <param name="view">Markdown 输出视图。</param>
    /// <returns>最大合法 <c>Viewport.Y</c> 值。</returns>
    internal static int ComputeMaxScrollY(Markdown view)
    {
        ArgumentNullException.ThrowIfNull(view);
        int contentHeight = view.GetContentSize().Height;
        if (contentHeight <= 0)
        {
            contentHeight = view.LineCount;
        }

        int viewportHeight = Math.Max(1, view.Viewport.Height);
        return Math.Max(0, contentHeight - viewportHeight);
    }

    /// <summary>
    /// 以模态弹窗形式启动 AI 助手对话并阻塞至用户关闭窗口。
    /// </summary>
    public void ShowModal()
    {
        _isClosed = false;
        _followOutput = true;
        CancellationTokenSource sessionCts = new();
        CancellationTokenSource? previousCts = Interlocked.Exchange(ref _sessionCts, sessionCts);
        previousCts?.Dispose();

        string workflowLabel = FormatWorkflowName(_request.Workflow, _loc);
        using SessionModalDialog dialog = new()
        {
            Title = _loc.Format("tui.agent.title", _runner.BinaryName, workflowLabel),
            Width = Dim.Percent(90),
            Height = Dim.Percent(88),
        };

        Markdown transcriptView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(INPUT_AREA_HEIGHT + 2),
            MarkdownPipeline = TuiThemeManager.GetCjkFriendlyMarkdownPipeline(),
            ShowCopyButtons = true,
            ShowHeadingPrefix = false,
            UseThemeBackground = false,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

        SpinnerView workingSpinner = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(INPUT_AREA_HEIGHT + 1),
            Width = 2,
            Height = 1,
            Style = new SpinnerStyle.Dots(),
            AutoSpin = false,
            Visible = false,
        };

        Label statusLabel = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(INPUT_AREA_HEIGHT + 1),
            Width = Dim.Fill(),
            Height = 1,
            Text = _loc.GetString("tui.agent.input_hint"),
        };

        Button sendButton = new()
        {
            Y = Pos.AnchorEnd(INPUT_AREA_HEIGHT),
            Text = _loc.GetString("tui.agent.send"),
            Enabled = false,
        };

        Button closeButton = new()
        {
            Y = Pos.AnchorEnd(INPUT_AREA_HEIGHT),
            Text = _loc.GetString("tui.agent.close"),
        };

        // TextView 保持 Multiline=true、WordWrap=true、EnterKeyAddsLine=true（Terminal.Gui v2 将 EnterKeyAddsLine 设 false 会静默关掉多行与换行），
        // 改为在 KeyDown 中按修饰键精确分流发送与换行。
        // Terminal.Gui 2.6.0 将内置 TextView 标为 Obsolete 并建议外置 Editor 包；在不引入额外依赖的前提下局部抑制 CS0618。
#pragma warning disable CS0618
        TextView inputView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = Pos.AnchorEnd(INPUT_AREA_HEIGHT),
            Width = Dim.Fill(Dim.Width(sendButton) + Dim.Width(closeButton) + 2),
            Height = INPUT_AREA_HEIGHT,
            Multiline = true,
            WordWrap = true,
            EnterKeyAddsLine = true,
            TabKeyAddsTab = false,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        AttachMultilineCursorFollow(inputView);
        sendButton.X = Pos.Right(inputView) + 1;
        closeButton.X = Pos.Right(sendButton) + 1;

        int savedViewportY = 0;
        bool updatingMarkdown = false;
        bool restoringViewport = false;

        void ApplyTrackedViewportPosition()
        {
            if (_isClosed || restoringViewport)
            {
                return;
            }

            restoringViewport = true;
            try
            {
                int maxScrollY = ComputeMaxScrollY(transcriptView);
                int targetY = _followOutput ? maxScrollY : Math.Clamp(savedViewportY, 0, maxScrollY);
                if (transcriptView.Viewport.Y != targetY || transcriptView.Viewport.X != 0)
                {
                    transcriptView.Viewport = transcriptView.Viewport with { X = 0, Y = targetY };
                }

                if (transcriptView.VerticalScrollBar.Value != transcriptView.Viewport.Y)
                {
                    transcriptView.VerticalScrollBar.Value = transcriptView.Viewport.Y;
                }
            }
            finally
            {
                restoringViewport = false;
            }
        }

        // Terminal.Gui 2.6.0 的 Markdown 在 SetMarkdown 后置位内部 _scrollToTopPending，
        // 并在 OnSubViewLayout 中把 Viewport.Y 重置为 0；在 SubViewsLaidOut（OnSubViewLayout 之后）恢复目标滚动位置，
        // 确保位于最底部时紧跟最新消息，而不在最底部时保持用户当前阅读行不动。
        transcriptView.SubViewsLaidOut += (_, _) => ApplyTrackedViewportPosition();

        transcriptView.ViewportChanged += (_, _) =>
        {
            // 严禁把 Markdown.Text 赋值/布局引起的内部 Viewport 重置误判为用户主动滚动，否则会错误关闭底部跟随。
            if (_isClosed || updatingMarkdown || restoringViewport)
            {
                return;
            }

            if (transcriptView.Viewport.X != 0)
            {
                restoringViewport = true;
                try
                {
                    transcriptView.Viewport = transcriptView.Viewport with { X = 0 };
                }
                finally
                {
                    restoringViewport = false;
                }
            }

            int maxScrollY = ComputeMaxScrollY(transcriptView);
            savedViewportY = transcriptView.Viewport.Y;
            _followOutput = savedViewportY >= maxScrollY;
        };

        void FlushMarkdownToUi()
        {
            if (_isClosed || Interlocked.Exchange(ref _markdownDirty, 0) == 0)
            {
                return;
            }

            string snapshot;
            lock (_transcriptLock)
            {
                snapshot = _markdownBuffer.ToString();
            }

            if (!_followOutput)
            {
                savedViewportY = transcriptView.Viewport.Y;
            }

            // 必须将 Text 赋值与 Layout 全程包在 updatingMarkdown=true 内，
            // 阻止 Markdown 重排触发的 ViewportChanged(Y=0) 破坏 _followOutput 与 savedViewportY。
            updatingMarkdown = true;
            try
            {
                transcriptView.Text = snapshot;
                transcriptView.Layout();
                ApplyTrackedViewportPosition();
            }
            finally
            {
                updatingMarkdown = false;
            }
        }

        void UpdateWorkingIndicatorUi()
        {
            if (_isClosed)
            {
                return;
            }

            bool working = Volatile.Read(ref _turnInFlight) != 0;
            if (working)
            {
                if (!workingSpinner.Visible)
                {
                    workingSpinner.Visible = true;
                    workingSpinner.AutoSpin = true;
                    statusLabel.X = Pos.Right(workingSpinner) + 1;
                }

                string baseStatus = Volatile.Read(ref _workingStatusText);
                if (string.IsNullOrWhiteSpace(baseStatus))
                {
                    baseStatus = _loc.GetString("tui.agent.working.thinking");
                }

                int elapsedSeconds = (int)(_turnStopwatch?.Elapsed.TotalSeconds ?? 0);
                statusLabel.Text = _loc.Format("tui.agent.working.elapsed", baseStatus, elapsedSeconds);
            }
            else
            {
                if (workingSpinner.Visible)
                {
                    workingSpinner.AutoSpin = false;
                    workingSpinner.Visible = false;
                    statusLabel.X = 0;
                }

                string hint = _loc.GetString("tui.agent.input_hint");
                if (!string.Equals(statusLabel.Text, hint, StringComparison.Ordinal))
                {
                    statusLabel.Text = hint;
                }
            }
        }

        void CloseDialog()
        {
            _isClosed = true;
            sessionCts.Cancel();
            _app.RequestStop(dialog);
        }

        void TriggerSend()
        {
            string reply = (inputView.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(reply))
            {
                return;
            }

            if (IsExitSlashCommand(reply))
            {
                inputView.Text = string.Empty;
                CloseDialog();
                return;
            }

            if (Volatile.Read(ref _turnInFlight) != 0)
            {
                return;
            }

            inputView.Text = string.Empty;
            inputView.SetFocus();
            _followOutput = true;
            AppendUserMessage(reply);
            FlushMarkdownToUi();
            StartTurnInBackground(reply, sendButton, FlushMarkdownToUi, UpdateWorkingIndicatorUi, sessionCts.Token);
        }

        inputView.KeyDown += (_, key) =>
        {
            if (IsNewLineKey(key))
            {
                key.Handled = true;
                _ = inputView.InvokeCommand(Command.NewLine);
                return;
            }

            if (IsSendKey(key))
            {
                key.Handled = true;
                TriggerSend();
            }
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
            CloseDialog();
        };

        dialog.Add(transcriptView, workingSpinner, statusLabel, inputView, sendButton, closeButton);
        inputView.SetFocus();

        AppendMarkdownChunk(
            $"*{_loc.Format("agent.session.starting", _runner.BinaryName, workflowLabel)}*\n\n");
        FlushMarkdownToUi();

        object? flushTimerToken = _app.AddTimeout(TimeSpan.FromMilliseconds(STREAM_FLUSH_INTERVAL_MS), () =>
        {
            if (_isClosed)
            {
                return false;
            }

            FlushMarkdownToUi();
            return true;
        });

        object? workingTimerToken = _app.AddTimeout(TimeSpan.FromMilliseconds(WORKING_TICK_INTERVAL_MS), () =>
        {
            if (_isClosed)
            {
                return false;
            }

            UpdateWorkingIndicatorUi();
            return true;
        });

        StartInitialSessionInBackground(sendButton, FlushMarkdownToUi, UpdateWorkingIndicatorUi, sessionCts.Token);

        try
        {
            _app.Run(dialog);
        }
        finally
        {
            _isClosed = true;
            if (flushTimerToken is not null)
            {
                _ = _app.RemoveTimeout(flushTimerToken);
            }

            if (workingTimerToken is not null)
            {
                _ = _app.RemoveTimeout(workingTimerToken);
            }

            workingSpinner.AutoSpin = false;
            CleanupSession();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CleanupSession();
    }

    private void StartInitialSessionInBackground(
        Button sendButton,
        Action flushUi,
        Action updateWorkingUi,
        CancellationToken cancellationToken)
    {
        BeginTurn(_loc.Format("tui.agent.working.starting", _runner.BinaryName), updateWorkingUi);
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

                    Volatile.Write(ref _workingStatusText, _loc.GetString("tui.agent.working.thinking"));
                    await StreamTurnAsync(startedSession, _initialPrompt, flushUi, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (IsHandledSessionException(ex))
                {
                    AppendMarkdownChunk($"\n\n> **{_loc.Format("agent.session.error", ex.Message)}**\n\n");
                }
                finally
                {
                    EndTurn(sendButton, flushUi, updateWorkingUi);
                }
            },
            CancellationToken.None);
    }

    private void StartTurnInBackground(
        string prompt,
        Button sendButton,
        Action flushUi,
        Action updateWorkingUi,
        CancellationToken cancellationToken)
    {
        IAgentSession? session = Volatile.Read(ref _session);
        if (session is null || Interlocked.CompareExchange(ref _turnInFlight, 1, 0) != 0)
        {
            return;
        }

        _turnStopwatch = Stopwatch.StartNew();
        Volatile.Write(ref _workingStatusText, _loc.GetString("tui.agent.working.thinking"));
        sendButton.Enabled = false;
        updateWorkingUi();

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await StreamTurnAsync(session, prompt, flushUi, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (IsHandledSessionException(ex))
                {
                    AppendMarkdownChunk($"\n\n> **{_loc.Format("agent.session.error", ex.Message)}**\n\n");
                }
                finally
                {
                    EndTurn(sendButton, flushUi, updateWorkingUi);
                }
            },
            CancellationToken.None);
    }

    private void BeginTurn(string initialStatus, Action updateWorkingUi)
    {
        Volatile.Write(ref _turnInFlight, 1);
        _turnStopwatch = Stopwatch.StartNew();
        Volatile.Write(ref _workingStatusText, initialStatus);
        TryInvokeOnUi(updateWorkingUi);
    }

    private void EndTurn(Button sendButton, Action flushUi, Action updateWorkingUi)
    {
        _turnStopwatch?.Stop();
        Volatile.Write(ref _turnInFlight, 0);
        TryInvokeOnUi(() =>
        {
            if (!_isClosed)
            {
                flushUi();
                sendButton.Enabled = true;
                updateWorkingUi();
            }
        });
    }

    private async Task StreamTurnAsync(
        IAgentSession session,
        string prompt,
        Action flushUi,
        CancellationToken cancellationToken)
    {
        bool emittedDelta = false;
        bool emittedAssistantOutput = false;
        await foreach (AgentStreamEvent evt in session.SendTurnAsync(prompt, cancellationToken).ConfigureAwait(false))
        {
            switch (evt.Kind)
            {
                case AgentEventKind.SessionStarted:
                    AppendMarkdownChunk($"`{_loc.Format("agent.session.started", evt.SessionId ?? "N/A")}`\n\n");
                    break;

                case AgentEventKind.ToolUse:
                    string toolName = evt.ToolName ?? evt.Text;
                    Volatile.Write(ref _workingStatusText, _loc.Format("tui.agent.working.tool", toolName));
                    AppendMarkdownChunk(
                        (emittedDelta ? "\n\n" : string.Empty) + $"- `{_loc.Format("agent.session.tool", toolName).Trim()}`\n\n");
                    emittedDelta = false;
                    TryInvokeOnUi(flushUi);
                    break;

                case AgentEventKind.Status:
                    if (!string.IsNullOrWhiteSpace(evt.Text))
                    {
                        Volatile.Write(ref _workingStatusText, evt.Text.Trim());
                    }

                    break;

                case AgentEventKind.AssistantTextDelta:
                    Volatile.Write(ref _workingStatusText, _loc.GetString("tui.agent.working.responding"));
                    AppendMarkdownChunk(evt.Text);
                    emittedDelta = true;
                    emittedAssistantOutput = true;
                    break;

                case AgentEventKind.AssistantMessage:
                    if (!emittedDelta && !string.IsNullOrEmpty(evt.Text))
                    {
                        AppendMarkdownChunk(evt.Text + "\n\n");
                        emittedAssistantOutput = true;
                    }
                    else if (emittedDelta)
                    {
                        AppendMarkdownChunk("\n\n");
                        emittedDelta = false;
                    }

                    TryInvokeOnUi(flushUi);
                    break;

                case AgentEventKind.Error:
                    AppendMarkdownChunk($"\n\n> **{_loc.Format("agent.session.error", evt.Text)}**\n\n");
                    emittedDelta = false;
                    TryInvokeOnUi(flushUi);
                    break;

                case AgentEventKind.TurnCompleted:
                    if (emittedDelta)
                    {
                        AppendMarkdownChunk("\n\n");
                        emittedDelta = false;
                    }
                    else if (!emittedAssistantOutput && !string.IsNullOrWhiteSpace(evt.Text))
                    {
                        AppendMarkdownChunk(evt.Text + "\n\n");
                    }

                    TryInvokeOnUi(flushUi);
                    break;
            }
        }
    }

    private void AppendUserMessage(string reply)
    {
        string normalized = reply.Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] lines = normalized.Split('\n');
        StringBuilder block = new();
        block.AppendLine();
        block.AppendLine("---");
        block.AppendLine(CultureInfo.InvariantCulture, $"> **{_loc.GetString("tui.agent.user_label")}:** {lines[0]}");
        for (int index = 1; index < lines.Length; index++)
        {
            block.AppendLine(CultureInfo.InvariantCulture, $"> {lines[index]}");
        }

        block.AppendLine();
        AppendMarkdownChunk(block.ToString());
    }

    private void AppendMarkdownChunk(string chunk)
    {
        if (_isClosed || string.IsNullOrEmpty(chunk))
        {
            return;
        }

        string normalized = chunk.Replace("\r\n", "\n", StringComparison.Ordinal);
        lock (_transcriptLock)
        {
            _markdownBuffer.Append(normalized);
        }

        Volatile.Write(ref _markdownDirty, 1);
    }

    private static bool IsExitSlashCommand(string text) =>
        string.Equals(text, "/done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(text, "/exit", StringComparison.OrdinalIgnoreCase)
        || string.Equals(text, "/quit", StringComparison.OrdinalIgnoreCase);

    private void TryInvokeOnUi(Action action)
    {
        if (_isClosed)
        {
            return;
        }

        try
        {
            _app.Invoke(action);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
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

    // 阻止子视图未消费的 Command.Accept（例如 Markdown 链接回车或按钮以外区域的 Enter）冒泡到 Dialog 误关闭会话窗；
    // 会话窗口仅允许通过「结束关闭」按钮、/done 指令或 Esc（Command.Quit）显式关闭。
    private sealed class SessionModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }
}
