using System.Drawing;
using System.Runtime.CompilerServices;
using Inver.Agents;
using Inver.App.Tui;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Xunit;

namespace Inver.App.Tests;

[Collection("TerminalGui")]
public sealed class AgentSessionDialogTests
{
    [Fact]
    public void CjkFriendlyMarkdownPipeline_RendersCjkPunctuationBoldCorrectly()
    {
        Markdig.MarkdownPipeline pipeline = TuiThemeManager.GetCjkFriendlyMarkdownPipeline();
        string html = Markdig.Markdown.ToHtml("前置**中文（括号）**后续与**“引号”**测试", pipeline);

        Assert.Contains("<strong>中文（括号）</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<strong>“引号”</strong>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InputKeyClassification_SupportsShiftCtrlEnterAndCtrlJNewLine_AndBareEnterSend()
    {
        Assert.True(AgentSessionDialog.IsSendKey(Key.Enter));
        Assert.False(AgentSessionDialog.IsNewLineKey(Key.Enter));

        Assert.True(AgentSessionDialog.IsNewLineKey(Key.Enter.WithShift));
        Assert.True(AgentSessionDialog.IsNewLineKey(Key.Enter.WithCtrl));
        Assert.True(AgentSessionDialog.IsNewLineKey(new Key(KeyCode.CtrlMask | (KeyCode)'\n')));
        Assert.True(AgentSessionDialog.IsNewLineKey(Key.J.WithCtrl));
        Assert.False(AgentSessionDialog.IsSendKey(Key.Enter.WithShift));
        Assert.False(AgentSessionDialog.IsSendKey(Key.Enter.WithCtrl));
    }

    [Fact]
    public async Task ShowModal_MultilineNewLine_MarkdownWrapping_SpinnerAndSlashDone_WorkWithoutDeadlock()
    {
        TuiThemeManager.ApplyTheme(TuiThemeMode.Dark);
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(120, 40);

        AsyncDisposeFakeRunner runner = new(slowTurnDelayMs: 80);
        AgentSessionRequest request = new()
        {
            WorkingDirectory = Environment.CurrentDirectory,
            ProjectId = "sora-test",
            Workflow = AgentWorkflowKind.InitLightweight,
        };

        using Window mainWindow = new()
        {
            Title = "Main",
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };

        AgentSessionDialog? createdDialogHost = null;
        bool modalOpened = false;
        bool modalReturned = false;
        bool observedSpinnerWhileWorking = false;
        bool sentTurn2Multiline = false;
        bool verifiedMarkdownEnterDoesNotClose = false;
        bool sentTurn3ByClick = false;
        bool closedBySlashDone = false;
        int tickCount = 0;

        Rectangle dialogViewport = Rectangle.Empty;
        Rectangle inputFrame = Rectangle.Empty;
        Rectangle sendFrame = Rectangle.Empty;
        Rectangle closeFrame = Rectangle.Empty;
        string finalMarkdown = string.Empty;
        bool hasHorizontalScrollBar = true;
        string? inputTextAfterEnter = null;
        bool sendEnabledImmediatelyAfterEnter = true;
        bool dialogStillRunningAfterEnter = false;
        bool inputFocusedAfterClickSend = false;

        app.AddTimeout(TimeSpan.FromMilliseconds(50), () =>
        {
            tickCount++;
            View? top = app.TopRunnableView;

            if (!modalOpened && ReferenceEquals(top, mainWindow))
            {
                modalOpened = true;
                _ = Task.Run(() => app.Invoke(() =>
                {
                    using AgentSessionDialog dialogHost = new(
                        app,
                        runner,
                        request,
                        "initial prompt",
                        new LocalizationService(LocalizationService.ZH_CN));
                    createdDialogHost = dialogHost;
                    dialogHost.ShowModal();
                    modalReturned = true;
                    app.RequestStop(mainWindow);
                }));
                return true;
            }

            if (top is Dialog dialog)
            {
                Markdown? transcriptView = dialog.SubViews.OfType<Markdown>().FirstOrDefault();
                SpinnerView? spinner = dialog.SubViews.OfType<SpinnerView>().FirstOrDefault();
#pragma warning disable CS0618
                TextView? inputView = dialog.SubViews.OfType<TextView>().FirstOrDefault();
#pragma warning restore CS0618
                List<Button> buttons = [.. dialog.SubViews.OfType<Button>()];
                Button? sendButton = buttons.FirstOrDefault();
                Button? closeButton = buttons.LastOrDefault();

                if (transcriptView is null || spinner is null || inputView is null || sendButton is null || closeButton is null)
                {
                    return true;
                }

                if (!sendButton.Enabled && spinner.Visible)
                {
                    observedSpinnerWhileWorking = true;
                }

                // 1. 首轮结束后验证多行输入（Shift+Enter 插入换行、Enter 发送）与布局无重叠。
                if (!sentTurn2Multiline && runner.CompletedTurns >= 1 && sendButton.Enabled)
                {
                    dialogViewport = dialog.Viewport;
                    inputFrame = inputView.Frame;
                    sendFrame = sendButton.Frame;
                    closeFrame = closeButton.Frame;
                    hasHorizontalScrollBar = (transcriptView.ViewportSettings & ViewportSettingsFlags.HasHorizontalScrollBar) != 0;

                    sentTurn2Multiline = true;
                    inputView.SetFocus();
                    inputView.Text = "第一行说明";
                    inputView.MoveEnd();
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter.WithShift);
                    inputView.InsertText("第二行补充");
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);

                    inputTextAfterEnter = inputView.Text;
                    sendEnabledImmediatelyAfterEnter = sendButton.Enabled;
                    dialogStillRunningAfterEnter = ((IRunnable)dialog).IsRunning && !((IRunnable)dialog).StopRequested;
                    return true;
                }

                // 2. 在 Markdown 视口聚焦时按 Enter 不应误关闭会话窗。
                if (sentTurn2Multiline && !verifiedMarkdownEnterDoesNotClose && runner.CompletedTurns >= 2 && sendButton.Enabled)
                {
                    verifiedMarkdownEnterDoesNotClose = true;
                    transcriptView.SetFocus();
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                    return true;
                }

                // 3. 验证鼠标点击发送按钮触发第 3 轮，且焦点安全归还到输入框。
                if (verifiedMarkdownEnterDoesNotClose && !sentTurn3ByClick && sendButton.Enabled)
                {
                    sentTurn3ByClick = true;
                    inputView.SetFocus();
                    inputView.Text = "第 3 轮追问";
                    Point sendScreenPos = sendButton.ViewportToScreen(new Point(1, 0));
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonPressed });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonReleased });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonClicked });
                    inputFocusedAfterClickSend = inputView.HasFocus;
                    return true;
                }

                // 4. 第 3 轮完成后输入 /done 按 Enter 优雅退出，且主线程绝不死锁。
                if (sentTurn3ByClick && !closedBySlashDone && runner.CompletedTurns >= 3 && sendButton.Enabled)
                {
                    closedBySlashDone = true;
                    finalMarkdown = transcriptView.Text ?? string.Empty;
                    inputView.SetFocus();
                    inputView.Text = "/done";
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                    return true;
                }
            }

            if (tickCount >= 180)
            {
                if (top is Dialog stuckDialog)
                {
                    app.RequestStop(stuckDialog);
                }

                app.RequestStop(mainWindow);
                return false;
            }

            return true;
        });

        app.Run(mainWindow);

        Assert.True(modalReturned, "ShowModal 未能正常退出。");
        Assert.True(observedSpinnerWhileWorking, "Agent 工作期间未展示工作态 Spinner 图标。");
        Assert.False(hasHorizontalScrollBar, "输出区应禁用横向滚动条。");
        Assert.True(dialogStillRunningAfterEnter, "按 Enter 发送回复不应关闭会话弹窗。");
        Assert.Equal(string.Empty, inputTextAfterEnter);
        Assert.False(sendEnabledImmediatelyAfterEnter);
        Assert.True(inputFocusedAfterClickSend);
        Assert.Equal(3, runner.CompletedTurns);
        Assert.Equal("initial prompt", runner.ReceivedPrompts[0]);
        Assert.Contains("第一行说明", runner.ReceivedPrompts[1], StringComparison.Ordinal);
        Assert.Contains("第二行补充", runner.ReceivedPrompts[1], StringComparison.Ordinal);
        Assert.Contains('\n', runner.ReceivedPrompts[1]);
        Assert.Equal("第 3 轮追问", runner.ReceivedPrompts[2]);

        Assert.Contains("Reply#1: initial prompt", finalMarkdown, StringComparison.Ordinal);
        Assert.Contains("**中文（测试）**", finalMarkdown, StringComparison.Ordinal);
        Assert.Contains("Reply#3: 第 3 轮追问", finalMarkdown, StringComparison.Ordinal);

        Assert.True(inputFrame.Right < sendFrame.Left, $"输入框({inputFrame})与发送按钮({sendFrame})重叠。");
        Assert.True(sendFrame.Right < closeFrame.Left, $"发送按钮({sendFrame})与关闭按钮({closeFrame})重叠。");
        Assert.True(closeFrame.Right <= dialogViewport.Width, $"关闭按钮({closeFrame})超出弹窗右边界({dialogViewport.Width})。");

        Assert.NotNull(createdDialogHost);
        await createdDialogHost!.LastCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, runner.DisposeCount);
    }

    [Fact]
    public async Task ShowModal_EscapeClosesMidTurnWithoutDeadlock_AndLayoutFitsInEnUs()
    {
        TuiThemeManager.ApplyTheme(TuiThemeMode.Dark);
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(100, 32);

        AsyncDisposeFakeRunner runner = new(slowTurnDelayMs: 15_000);
        AgentSessionRequest request = new()
        {
            WorkingDirectory = Environment.CurrentDirectory,
            ProjectId = "demo-en",
            Workflow = AgentWorkflowKind.CodeConflictDiagnose,
        };

        using Window mainWindow = new()
        {
            Title = "Main",
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };

        AgentSessionDialog? createdDialogHost = null;
        bool modalOpened = false;
        bool modalReturned = false;
        bool pressedEsc = false;
        int tickCount = 0;

        Rectangle dialogViewport = Rectangle.Empty;
        Rectangle sendFrame = Rectangle.Empty;
        Rectangle closeFrame = Rectangle.Empty;
        bool sendEnabledDuringTurn1 = true;

        app.AddTimeout(TimeSpan.FromMilliseconds(50), () =>
        {
            tickCount++;
            View? top = app.TopRunnableView;

            if (!modalOpened && ReferenceEquals(top, mainWindow))
            {
                modalOpened = true;
                _ = Task.Run(() => app.Invoke(() =>
                {
                    using AgentSessionDialog dialogHost = new(
                        app,
                        runner,
                        request,
                        "slow initial prompt",
                        new LocalizationService(LocalizationService.EN_US));
                    createdDialogHost = dialogHost;
                    dialogHost.ShowModal();
                    modalReturned = true;
                    app.RequestStop(mainWindow);
                }));
                return true;
            }

            if (!pressedEsc && runner.StartedTurns >= 1 && top is Dialog dialog)
            {
                List<Button> buttons = [.. dialog.SubViews.OfType<Button>()];
                if (buttons.Count >= 2)
                {
                    dialogViewport = dialog.Viewport;
                    sendFrame = buttons[0].Frame;
                    closeFrame = buttons[^1].Frame;
                    sendEnabledDuringTurn1 = buttons[0].Enabled;
                }

                pressedEsc = true;
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Esc);
                return true;
            }

            if (tickCount >= 120)
            {
                if (top is Dialog stuckDialog)
                {
                    app.RequestStop(stuckDialog);
                }

                app.RequestStop(mainWindow);
                return false;
            }

            return true;
        });

        app.Run(mainWindow);

        Assert.True(modalReturned, "首轮进行中按 Esc 未能立即退出弹窗。");
        Assert.False(sendEnabledDuringTurn1, "首轮回复进行中发送按钮应处于禁用态。");
        Assert.True(sendFrame.Right < closeFrame.Left);
        Assert.True(closeFrame.Right <= dialogViewport.Width);

        Assert.NotNull(createdDialogHost);
        await createdDialogHost!.LastCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, runner.DisposeCount);
    }

    private sealed class AsyncDisposeFakeRunner : IAgentRunner
    {
        private readonly int _slowTurnDelayMs;
        private readonly Lock _promptLock = new();
        private readonly List<string> _receivedPrompts = [];

        public int StartedTurns;
        public int CompletedTurns;
        public int DisposeCount;

        public AsyncDisposeFakeRunner(int slowTurnDelayMs)
        {
            _slowTurnDelayMs = slowTurnDelayMs;
        }

        public IReadOnlyList<string> ReceivedPrompts
        {
            get
            {
                lock (_promptLock)
                {
                    return [.. _receivedPrompts];
                }
            }
        }

        public AgentKind Kind => AgentKind.Antigravity;

        public string BinaryName => "agy";

        public bool TryResolveExecutable(out string? executablePath)
        {
            executablePath = "agy";
            return true;
        }

        public Task<IAgentSession> StartSessionAsync(
            AgentSessionRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IAgentSession>(new AsyncDisposeFakeSession(this, _slowTurnDelayMs));

        internal void RecordPrompt(string prompt)
        {
            lock (_promptLock)
            {
                _receivedPrompts.Add(prompt);
            }
        }
    }

    private sealed class AsyncDisposeFakeSession : IAgentSession
    {
        private readonly AsyncDisposeFakeRunner _owner;
        private readonly int _turnDelayMs;

        public AsyncDisposeFakeSession(AsyncDisposeFakeRunner owner, int turnDelayMs)
        {
            _owner = owner;
            _turnDelayMs = turnDelayMs;
        }

        public AgentKind Kind => AgentKind.Antigravity;

        public string? SessionId => "fake-session-01";

        public async IAsyncEnumerable<AgentStreamEvent> SendTurnAsync(
            string prompt,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int turn = Interlocked.Increment(ref _owner.StartedTurns);
            _owner.RecordPrompt(prompt);

            if (turn == 1)
            {
                yield return new AgentStreamEvent
                {
                    Kind = AgentEventKind.SessionStarted,
                    SessionId = SessionId,
                    Text = "init",
                };
            }

            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.Status,
                SessionId = SessionId,
                Text = "分析上下文中...",
            };

            await Task.Delay(_turnDelayMs, cancellationToken).ConfigureAwait(false);
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantTextDelta,
                SessionId = SessionId,
                Text = $"**中文（测试）**Reply#{turn}: {prompt}",
            };
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.TurnCompleted,
                SessionId = SessionId,
                Text = string.Empty,
                IsFinalTurnEvent = true,
            };

            Interlocked.Increment(ref _owner.CompletedTurns);
        }

        public async ValueTask DisposeAsync()
        {
            await Task.Delay(50);
            Interlocked.Increment(ref _owner.DisposeCount);
        }
    }
}
