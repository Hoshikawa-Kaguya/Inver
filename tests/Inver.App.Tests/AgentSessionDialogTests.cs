using System.Drawing;
using System.Runtime.CompilerServices;
using Inver.Agents;
using Inver.App.Tui;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Xunit;

namespace Inver.App.Tests;

public sealed class AgentSessionDialogTests
{
    [Fact]
    public async Task ShowModal_EnterAndClickSendMultiTurn_AndCloseDoesNotDeadlockUnderMainLoopSyncContext()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(120, 40);

        AsyncDisposeFakeRunner runner = new(slowTurnDelayMs: 60);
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
        bool sentTurn2ByEnter = false;
        bool verifiedListEnterDoesNotClose = false;
        bool sentTurn3ByClick = false;
        bool clickedClose = false;
        int tickCount = 0;

        Rectangle dialogViewport = Rectangle.Empty;
        Rectangle inputFrame = Rectangle.Empty;
        Rectangle sendFrame = Rectangle.Empty;
        Rectangle closeFrame = Rectangle.Empty;
        List<string> finalTranscript = [];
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
                    // 在 MainLoopSyncContext 活跃的主循环 Invoke 回调中嵌套打开模态弹窗（与 InverTuiHost 真实调用路径一致）。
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
                ListView? transcriptView = dialog.SubViews.OfType<ListView>().FirstOrDefault();
                TextField? inputField = dialog.SubViews.OfType<TextField>().FirstOrDefault();
                List<Button> buttons = [.. dialog.SubViews.OfType<Button>()];
                Button? sendButton = buttons.FirstOrDefault();
                Button? closeButton = buttons.LastOrDefault();

                if (transcriptView is null || inputField is null || sendButton is null || closeButton is null)
                {
                    return true;
                }

                // 1. 首轮结束后验证中文按钮布局不越界不重叠，然后在输入框输入中文并按 Enter 发送第 2 轮。
                if (!sentTurn2ByEnter && runner.CompletedTurns >= 1 && sendButton.Enabled)
                {
                    dialogViewport = dialog.Viewport;
                    inputFrame = inputField.Frame;
                    sendFrame = sendButton.Frame;
                    closeFrame = closeButton.Frame;

                    sentTurn2ByEnter = true;
                    inputField.SetFocus();
                    inputField.Text = "1.当前阶段为稳定维护阶段。2.是。";
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                    inputTextAfterEnter = inputField.Text;
                    sendEnabledImmediatelyAfterEnter = sendButton.Enabled;
                    dialogStillRunningAfterEnter = ((IRunnable)dialog).IsRunning && !((IRunnable)dialog).StopRequested;
                    return true;
                }

                // 2. 在对话列表聚焦时按 Enter 也不应误关闭会话窗。
                if (sentTurn2ByEnter && !verifiedListEnterDoesNotClose && runner.CompletedTurns >= 2 && sendButton.Enabled)
                {
                    verifiedListEnterDoesNotClose = true;
                    transcriptView.SetFocus();
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                    return true;
                }

                // 3. 验证鼠标点击发送按钮触发第 3 轮，且禁用发送按钮前已将焦点安全归还到输入框。
                if (verifiedListEnterDoesNotClose && !sentTurn3ByClick && sendButton.Enabled)
                {
                    sentTurn3ByClick = true;
                    inputField.SetFocus();
                    inputField.Text = "第 3 轮追问";
                    Point sendScreenPos = sendButton.ViewportToScreen(new Point(1, 0));
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonPressed });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonReleased });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = sendScreenPos, Flags = MouseFlags.LeftButtonClicked });
                    inputFocusedAfterClickSend = inputField.HasFocus;
                    return true;
                }

                // 4. 第 3 轮完成后点击结束关闭按钮，验证主线程绝不与异步 DisposeAsync 发生死锁。
                if (sentTurn3ByClick && !clickedClose && runner.CompletedTurns >= 3 && sendButton.Enabled)
                {
                    clickedClose = true;
                    if (transcriptView.Source is not null)
                    {
                        for (int index = 0; index < transcriptView.Source.Count; index++)
                        {
                            finalTranscript.Add(transcriptView.Source.ToList()[index]?.ToString() ?? string.Empty);
                        }
                    }

                    Point closeScreenPos = closeButton.ViewportToScreen(new Point(1, 0));
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = closeScreenPos, Flags = MouseFlags.LeftButtonPressed });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = closeScreenPos, Flags = MouseFlags.LeftButtonReleased });
                    app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = closeScreenPos, Flags = MouseFlags.LeftButtonClicked });
                    return true;
                }
            }

            if (tickCount >= 160)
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

        Assert.True(modalReturned, "ShowModal 未能正常退出（疑似发生主循环死锁或关闭按钮失效）。");
        Assert.True(dialogStillRunningAfterEnter, "在输入框按 Enter 发送回复不应关闭会话弹窗。");
        Assert.Equal(string.Empty, inputTextAfterEnter);
        Assert.False(sendEnabledImmediatelyAfterEnter);
        Assert.True(inputFocusedAfterClickSend);
        Assert.Equal(3, runner.CompletedTurns);
        Assert.Equal(["initial prompt", "1.当前阶段为稳定维护阶段。2.是。", "第 3 轮追问"], runner.ReceivedPrompts);

        string joinedTranscript = string.Join('\n', finalTranscript);
        Assert.Contains("Reply#1: initial prompt", joinedTranscript, StringComparison.Ordinal);
        Assert.Contains("> 1.当前阶段为稳定维护阶段。2.是。", joinedTranscript, StringComparison.Ordinal);
        Assert.Contains("Reply#2: 1.当前阶段为稳定维护阶段。2.是。", joinedTranscript, StringComparison.Ordinal);
        Assert.Contains("Reply#3: 第 3 轮追问", joinedTranscript, StringComparison.Ordinal);

        // 验证中文按钮布局完全落在弹窗可视区内且彼此无重叠。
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

            await Task.Delay(_turnDelayMs, cancellationToken).ConfigureAwait(false);
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantTextDelta,
                SessionId = SessionId,
                Text = $"Reply#{turn}: {prompt}",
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
            // 故意不写 ConfigureAwait(false)，以真实复现旧版在 UI 线程同步阻塞 Wait 时的 MainLoopSyncContext 死锁风险。
            await Task.Delay(50);
            Interlocked.Increment(ref _owner.DisposeCount);
        }
    }
}
