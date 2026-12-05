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

    [Fact]
    public async Task ShowModal_AutoScrollsOnlyWhenAtBottom_AndUsesFriendlyTitle()
    {
        TuiThemeManager.ApplyTheme(TuiThemeMode.Dark);
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(100, 30);

        TaskCompletionSource<bool> releasePhase2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releasePhase3 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StagedStreamingFakeRunner runner = new(releasePhase2.Task, releasePhase3.Task);
        AgentSessionRequest request = new()
        {
            WorkingDirectory = Environment.CurrentDirectory,
            ProjectId = "scroll-test",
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
        int stage = 0;
        int tickCount = 0;

        string? dialogTitle = null;
        int phase1Y = -1;
        int phase1Max = -1;
        int scrolledUpTargetY = -1;
        int phase2Y = -1;
        int phase2Max = -1;
        int phase3Y = -1;
        int phase3Max = -1;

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
                        "scroll test prompt",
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
                if (transcriptView is null)
                {
                    return true;
                }

                // 阶段 1：等待首批长输出渲染完成，验证处于底部时自动滚动至最底端。
                if (stage == 0 && (transcriptView.Text ?? string.Empty).Contains("P1-LINE-30", StringComparison.Ordinal))
                {
                    dialogTitle = dialog.Title;
                    phase1Max = AgentSessionDialog.ComputeMaxScrollY(transcriptView);
                    phase1Y = transcriptView.Viewport.Y;
                    if (phase1Max > 0)
                    {
                        // 向上滚动 6 行离开底部，随后放行阶段 2 流式输出。
                        transcriptView.ScrollVertical(-6);
                        scrolledUpTargetY = transcriptView.Viewport.Y;
                        stage = 1;
                        releasePhase2.TrySetResult(true);
                    }

                    return true;
                }

                // 阶段 2：等待第二批长输出渲染完成，验证不在底部时视图不自动滚到底部。
                if (stage == 1 && (transcriptView.Text ?? string.Empty).Contains("P2-LINE-30", StringComparison.Ordinal))
                {
                    phase2Max = AgentSessionDialog.ComputeMaxScrollY(transcriptView);
                    phase2Y = transcriptView.Viewport.Y;

                    // 重新滚动回最底部，随后放行阶段 3 流式输出。
                    transcriptView.Viewport = transcriptView.Viewport with { X = 0, Y = phase2Max };
                    stage = 2;
                    releasePhase3.TrySetResult(true);
                    return true;
                }

                // 阶段 3：等待第三批长输出渲染完成，验证滚回最底部后自动跟随恢复生效。
                if (stage == 2 && (transcriptView.Text ?? string.Empty).Contains("P3-LINE-30", StringComparison.Ordinal))
                {
                    phase3Max = AgentSessionDialog.ComputeMaxScrollY(transcriptView);
                    phase3Y = transcriptView.Viewport.Y;
                    stage = 3;
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Esc);
                    return true;
                }
            }

            if (tickCount >= 200)
            {
                releasePhase2.TrySetResult(true);
                releasePhase3.TrySetResult(true);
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

        Assert.True(modalReturned, "滚动测试弹窗未能正常关闭。");
        Assert.Equal("AI 助手 — agy · 轻量初始化", dialogTitle);
        Assert.True(phase1Max > 0, $"阶段 1 内容应超出视口高度（max={phase1Max}）。");
        Assert.Equal(phase1Max, phase1Y);
        Assert.True(scrolledUpTargetY < phase1Max, $"应成功上滚离开底部（y={scrolledUpTargetY}, max={phase1Max}）。");
        Assert.True(phase2Max > phase1Max, $"阶段 2 内容应继续增长（max2={phase2Max}, max1={phase1Max}）。");
        Assert.Equal(scrolledUpTargetY, phase2Y);
        Assert.True(phase3Max > phase2Max, $"阶段 3 内容应继续增长（max3={phase3Max}, max2={phase2Max}）。");
        Assert.Equal(phase3Max, phase3Y);

        Assert.NotNull(createdDialogHost);
        await createdDialogHost!.LastCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShowModal_InputView_KeepsCursorVisibleWhenTypingBeyondHeight()
    {
        TuiThemeManager.ApplyTheme(TuiThemeMode.Dark);
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(100, 30);

        AsyncDisposeFakeRunner runner = new(slowTurnDelayMs: 30);
        AgentSessionRequest request = new()
        {
            WorkingDirectory = Environment.CurrentDirectory,
            ProjectId = "input-scroll-test",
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
        int phase = 0;
        int tickCount = 0;
        List<string> trace = [];

        int viewportHeight = -1;
        int rowAfterNewLines = -1;
        int viewportYAfterNewLines = -1;
        int rowAfterTypingChar = -1;
        int viewportYAfterTypingChar = -1;
        int rowAfterWrapTyping = -1;
        int viewportYAfterWrapTyping = -1;
        int rowAfterScrollUpThenType = -1;
        int viewportYAfterScrollUpThenType = -1;
        int viewportYAfterMouseScrollUp = -1;
        int viewportYAfterIdleTick = -1;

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
                        "input scroll prompt",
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
#pragma warning disable CS0618
                TextView? inputView = dialog.SubViews.OfType<TextView>().FirstOrDefault();
#pragma warning restore CS0618
                if (inputView is null)
                {
                    return true;
                }

                // 阶段 0：输入 6 行（超过 4 行高度），让每阶段之间经过完整的主循环 Layout + Draw。
                if (phase == 0 && runner.CompletedTurns >= 1)
                {
                    inputView.SetFocus();
                    viewportHeight = Math.Max(1, inputView.Viewport.Height);
                    for (int lineIdx = 1; lineIdx <= 6; lineIdx++)
                    {
                        foreach (char ch in $"line{lineIdx}")
                        {
                            _ = app.Keyboard.RaiseKeyDownEvent(new Key(ch));
                        }

                        if (lineIdx < 6)
                        {
                            _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter.WithShift);
                        }
                    }

                    trace.Add($"afterP0: row={inputView.CurrentRow} lines={inputView.Lines} vpY={inputView.Viewport.Y} vpH={inputView.Viewport.Height}");
                    phase = 1;
                    return true;
                }

                // 阶段 1：经过一帧渲染后检查位置，并在第 6 行继续键入单个字符（含中文宽字符）。
                if (phase == 1)
                {
                    rowAfterNewLines = inputView.CurrentRow;
                    viewportYAfterNewLines = inputView.Viewport.Y;

                    _ = app.Keyboard.RaiseKeyDownEvent(new Key('x'));
                    _ = app.Keyboard.RaiseKeyDownEvent(new Key((KeyCode)'中'));
                    trace.Add($"afterP1Key: row={inputView.CurrentRow} lines={inputView.Lines} vpY={inputView.Viewport.Y}");
                    phase = 2;
                    return true;
                }

                // 阶段 2：再经过一帧渲染检查，随后输入会触发多行自动换行的超长段落（不按 Shift+Enter）。
                if (phase == 2)
                {
                    rowAfterTypingChar = inputView.CurrentRow;
                    viewportYAfterTypingChar = inputView.Viewport.Y;

                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter.WithShift);
                    string longSegment = new('a', Math.Max(80, (inputView.Viewport.Width * 3) + 10));
                    foreach (char ch in longSegment)
                    {
                        _ = app.Keyboard.RaiseKeyDownEvent(new Key(ch));
                    }

                    trace.Add($"afterP2Wrap: row={inputView.CurrentRow} lines={inputView.Lines} vpY={inputView.Viewport.Y}");
                    phase = 3;
                    return true;
                }

                // 阶段 3：验证超长自动换行后最新输入行可见；随后模拟滚到顶部后再键入字符，验证立即滚回最新输入行。
                if (phase == 3)
                {
                    rowAfterWrapTyping = inputView.CurrentRow;
                    viewportYAfterWrapTyping = inputView.Viewport.Y;

                    inputView.Viewport = inputView.Viewport with { Y = 0 };
                    _ = app.Keyboard.RaiseKeyDownEvent(new Key('z'));
                    trace.Add($"afterP3ScrollUpThenType: row={inputView.CurrentRow} vpY={inputView.Viewport.Y}");
                    phase = 4;
                    return true;
                }

                // 阶段 4：验证键入后视口已回正，再模拟不输入时手动滚回顶部，确认空闲状态下可自由回看顶部行。
                if (phase == 4)
                {
                    rowAfterScrollUpThenType = inputView.CurrentRow;
                    viewportYAfterScrollUpThenType = inputView.Viewport.Y;

                    inputView.Viewport = inputView.Viewport with { Y = 0 };
                    phase = 5;
                    return true;
                }

                if (phase == 5 && tickCount >= 22)
                {
                    viewportYAfterMouseScrollUp = inputView.Viewport.Y;

                    // 再次键入一个字符并经过一帧后，确认最新行重新回到可视范围内且空闲定时器不会重置回顶部。
                    _ = app.Keyboard.RaiseKeyDownEvent(new Key('!'));
                    phase = 6;
                    return true;
                }

                if (phase == 6 && tickCount >= 28)
                {
                    viewportYAfterIdleTick = inputView.Viewport.Y;
                    phase = 7;
                    _ = app.Keyboard.RaiseKeyDownEvent(Key.Esc);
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

        string traceText = string.Join(" | ", trace);
        Assert.True(modalReturned, $"输入框滚动测试弹窗未能正常关闭。trace={traceText}");
        Assert.True(rowAfterNewLines >= viewportHeight, $"应超过可视行数（row={rowAfterNewLines}, h={viewportHeight}）。trace={traceText}");
        Assert.True(
            rowAfterNewLines >= viewportYAfterNewLines && rowAfterNewLines < viewportYAfterNewLines + viewportHeight,
            $"多行换行后最新行不可见：row={rowAfterNewLines}, viewportY={viewportYAfterNewLines}, h={viewportHeight} | {traceText}");
        Assert.True(
            rowAfterTypingChar >= viewportYAfterTypingChar && rowAfterTypingChar < viewportYAfterTypingChar + viewportHeight,
            $"在最新行键入字符后输入框滚回顶部：row={rowAfterTypingChar}, viewportY={viewportYAfterTypingChar}, h={viewportHeight} | {traceText}");
        Assert.True(
            rowAfterWrapTyping >= viewportYAfterWrapTyping && rowAfterWrapTyping < viewportYAfterWrapTyping + viewportHeight,
            $"自动换行输入后最新行不可见：row={rowAfterWrapTyping}, viewportY={viewportYAfterWrapTyping}, h={viewportHeight} | {traceText}");
        Assert.True(
            rowAfterScrollUpThenType >= viewportYAfterScrollUpThenType && rowAfterScrollUpThenType < viewportYAfterScrollUpThenType + viewportHeight,
            $"滚动到顶部后再键入字符未能回到最新输入行：row={rowAfterScrollUpThenType}, viewportY={viewportYAfterScrollUpThenType}, h={viewportHeight} | {traceText}");
        Assert.Equal(0, viewportYAfterMouseScrollUp);
        Assert.True(
            rowAfterScrollUpThenType >= viewportYAfterIdleTick && rowAfterScrollUpThenType < viewportYAfterIdleTick + viewportHeight,
            $"定时刷新后输入框滚回顶部：row={rowAfterScrollUpThenType}, viewportY={viewportYAfterIdleTick}, h={viewportHeight} | {traceText}");

        Assert.NotNull(createdDialogHost);
        await createdDialogHost!.LastCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class StagedStreamingFakeRunner : IAgentRunner
    {
        private readonly Task _phase2Gate;
        private readonly Task _phase3Gate;

        public StagedStreamingFakeRunner(Task phase2Gate, Task phase3Gate)
        {
            _phase2Gate = phase2Gate;
            _phase3Gate = phase3Gate;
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
            => Task.FromResult<IAgentSession>(new StagedStreamingFakeSession(_phase2Gate, _phase3Gate));
    }

    private sealed class StagedStreamingFakeSession : IAgentSession
    {
        private readonly Task _phase2Gate;
        private readonly Task _phase3Gate;

        public StagedStreamingFakeSession(Task phase2Gate, Task phase3Gate)
        {
            _phase2Gate = phase2Gate;
            _phase3Gate = phase3Gate;
        }

        public AgentKind Kind => AgentKind.Antigravity;

        public string? SessionId => "scroll-session-01";

        public async IAsyncEnumerable<AgentStreamEvent> SendTurnAsync(
            string prompt,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantTextDelta,
                SessionId = SessionId,
                Text = BuildBatch("P1"),
            };

            await _phase2Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantTextDelta,
                SessionId = SessionId,
                Text = BuildBatch("P2"),
            };

            await _phase3Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantTextDelta,
                SessionId = SessionId,
                Text = BuildBatch("P3"),
            };

            yield return new AgentStreamEvent
            {
                Kind = AgentEventKind.TurnCompleted,
                SessionId = SessionId,
                Text = string.Empty,
                IsFinalTurnEvent = true,
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string BuildBatch(string prefix)
        {
            System.Text.StringBuilder sb = new();
            for (int index = 1; index <= 30; index++)
            {
                sb.Append(prefix).Append("-LINE-").Append(index).Append("\n\n");
            }

            return sb.ToString();
        }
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
