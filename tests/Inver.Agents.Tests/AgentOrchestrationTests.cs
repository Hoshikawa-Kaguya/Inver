using System.Text;
using Inver.Agents;
using Inver.Core.Configuration;
using Inver.Core.Import;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Xunit;

namespace Inver.Agents.Tests;

public sealed class AgentOrchestrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;

    public AgentOrchestrationTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-agents-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public void StreamJsonEventParser_ParsesStreamJsonAndCodexJsonlEventsAccurately()
    {
        IReadOnlyList<AgentStreamEvent> initEvents = StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"system","subtype":"init","session_id":"sess-abc-123"}""");
        Assert.Single(initEvents);
        Assert.Equal(AgentEventKind.SessionStarted, initEvents[0].Kind);
        Assert.Equal("sess-abc-123", initEvents[0].SessionId);

        // Claude Code 启动期 hook_started / hook_response 不应触发重复的 SessionStarted 事件。
        Assert.Empty(StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"system","subtype":"hook_started","session_id":"sess-abc-123"}"""));
        Assert.Empty(StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"system","subtype":"hook_response","session_id":"sess-abc-123"}"""));

        // Antigravity (agy) 真实 stream-json 协议事件（event: init / step_update / result）。
        IReadOnlyList<AgentStreamEvent> agyInit = StreamJsonEventParser.ParseStreamJsonLine(
            """{"event":"init","conversation_id":"conv-agy-01","init":{"cwd":"D:\\DEV"}}""");
        Assert.Single(agyInit);
        Assert.Equal(AgentEventKind.SessionStarted, agyInit[0].Kind);
        Assert.Equal("conv-agy-01", agyInit[0].SessionId);

        IReadOnlyList<AgentStreamEvent> agyDelta = StreamJsonEventParser.ParseStreamJsonLine(
            """{"event":"step_update","step_update":{"conversation_id":"conv-agy-01","step_index":1,"state":"ACTIVE","step_type":"agent_response","text_delta":"Hi "}}""");
        Assert.Single(agyDelta);
        Assert.Equal(AgentEventKind.AssistantTextDelta, agyDelta[0].Kind);
        Assert.Equal("Hi ", agyDelta[0].Text);

        IReadOnlyList<AgentStreamEvent> agyTool = StreamJsonEventParser.ParseStreamJsonLine(
            """{"event":"step_update","step_update":{"conversation_id":"conv-agy-01","step_index":2,"state":"ACTIVE","step_type":"tool_call","tool_name":"inver_bootstrap"}}""");
        Assert.Single(agyTool);
        Assert.Equal(AgentEventKind.ToolUse, agyTool[0].Kind);
        Assert.Equal("inver_bootstrap", agyTool[0].ToolName);

        IReadOnlyList<AgentStreamEvent> agyDone = StreamJsonEventParser.ParseStreamJsonLine(
            """{"event":"result","result":{"conversation_id":"conv-agy-01","status":"SUCCESS","response":"Hi there"}}""");
        Assert.Single(agyDone);
        Assert.Equal(AgentEventKind.TurnCompleted, agyDone[0].Kind);
        Assert.Equal("Hi there", agyDone[0].Text);
        Assert.True(agyDone[0].IsFinalTurnEvent);

        IReadOnlyList<AgentStreamEvent> agyErr = StreamJsonEventParser.ParseStreamJsonLine(
            """{"event":"result","result":{"conversation_id":"conv-agy-01","status":"ERROR","error":"bad input"}}""");
        Assert.Single(agyErr);
        Assert.Equal(AgentEventKind.Error, agyErr[0].Kind);
        Assert.Equal("bad input", agyErr[0].Text);
        Assert.True(agyErr[0].IsFinalTurnEvent);

        IReadOnlyList<AgentStreamEvent> deltaEvents = StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello "}}}""");
        Assert.Single(deltaEvents);
        Assert.Equal(AgentEventKind.AssistantTextDelta, deltaEvents[0].Kind);
        Assert.Equal("Hello ", deltaEvents[0].Text);

        IReadOnlyList<AgentStreamEvent> assistantEvents = StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"assistant","session_id":"sess-abc-123","message":{"content":[{"type":"tool_use","name":"inver_write"},{"type":"text","text":"Done"}]}}""");
        Assert.Equal(2, assistantEvents.Count);
        Assert.Equal(AgentEventKind.ToolUse, assistantEvents[0].Kind);
        Assert.Equal("inver_write", assistantEvents[0].ToolName);
        Assert.Equal(AgentEventKind.AssistantMessage, assistantEvents[1].Kind);
        Assert.Equal("Done", assistantEvents[1].Text);

        IReadOnlyList<AgentStreamEvent> resultEvents = StreamJsonEventParser.ParseStreamJsonLine(
            """{"type":"result","subtype":"success","session_id":"sess-abc-123","result":"OK","is_error":false}""");
        Assert.Single(resultEvents);
        Assert.Equal(AgentEventKind.TurnCompleted, resultEvents[0].Kind);
        Assert.True(resultEvents[0].IsFinalTurnEvent);

        // Codex JSONL 事件解析校验：item.updated 不应重复产出消息，仅 item.completed 产出一次。
        IReadOnlyList<AgentStreamEvent> codexStart = StreamJsonEventParser.ParseCodexJsonLine(
            """{"type":"thread.started","thread_id":"thr-codex-42"}""");
        Assert.Single(codexStart);
        Assert.Equal(AgentEventKind.SessionStarted, codexStart[0].Kind);
        Assert.Equal("thr-codex-42", codexStart[0].SessionId);

        Assert.Empty(StreamJsonEventParser.ParseCodexJsonLine(
            """{"type":"item.updated","item":{"type":"agent_message","text":"Analyz"}}"""));

        IReadOnlyList<AgentStreamEvent> codexMsg = StreamJsonEventParser.ParseCodexJsonLine(
            """{"type":"item.completed","item":{"type":"agent_message","text":"Analyzed."}}""");
        Assert.Single(codexMsg);
        Assert.Equal(AgentEventKind.AssistantMessage, codexMsg[0].Kind);
        Assert.Equal("Analyzed.", codexMsg[0].Text);

        IReadOnlyList<AgentStreamEvent> codexEnd = StreamJsonEventParser.ParseCodexJsonLine(
            """{"type":"turn.completed"}""");
        Assert.Single(codexEnd);
        Assert.Equal(AgentEventKind.TurnCompleted, codexEnd[0].Kind);
        Assert.True(codexEnd[0].IsFinalTurnEvent);
    }

    [Fact]
    public void AgentWorkflowPromptBuilder_ProducesLocalizedPromptsWithMandatoryGuardrails()
    {
        CodebaseInspectionReport report = new()
        {
            RepoPath = @"D:\DEV\Demo",
            SourceFileCount = 720,
            TotalLinesOfCode = 95_000,
            TopLevelDirCount = 12,
            ClarityScore = 45,
            RiskLevel = TokenRiskLevel.High,
            RecommendedInitMode = InitMode.Lightweight,
            SampleRootEntries = ["src/", "README.md", "Inver.slnx"],
            GitHistory = new GitHistoryMetrics
            {
                TotalCommitCount = 120,
                Recent30DayCommitCount = 18,
                RecentCommitSummaries = ["a1b2c3d feat: initial engine"],
            },
        };

        AgentWorkflowPromptBuilder zhBuilder = new(new LocalizationService(LocalizationService.ZH_CN));
        AgentWorkflowPromptBuilder enBuilder = new(new LocalizationService(LocalizationService.EN_US));

        string zhLight = zhBuilder.BuildInitLightweightPrompt("Projects/Demo", @"D:\DEV\Demo", report);
        string enLight = enBuilder.BuildInitLightweightPrompt("Projects/Demo", @"D:\DEV\Demo", report);

        Assert.Contains("严禁全仓地毯式扫描", zhLight, StringComparison.Ordinal);
        Assert.Contains("a1b2c3d feat: initial engine", zhLight, StringComparison.Ordinal);
        Assert.Contains("DO NOT scan the whole repository", enLight, StringComparison.Ordinal);
        Assert.Contains("Inver.slnx", enLight, StringComparison.Ordinal);

        string zhDiag = zhBuilder.BuildCodeConflictDiagnosePrompt("Projects/Demo", @"D:\DEV\Demo", "diverged", "git status");
        string enDiag = enBuilder.BuildCodeConflictDiagnosePrompt("Projects/Demo", @"D:\DEV\Demo", "diverged", "git status");
        Assert.Contains("绝对禁止修改任何代码文件", zhDiag, StringComparison.Ordinal);
        Assert.Contains("NEVER modify any file in the code repository", enDiag, StringComparison.Ordinal);

        ImportExecutionResult importResult = new()
        {
            ImportedTrackedFiles = ["plans/imported/p1.md"],
            ImportedScratchFiles = ["scratch/imported/dump.bin"],
        };
        string enReorg = enBuilder.BuildImportReorganizePrompt("Projects/Demo", @"D:\DEV\Demo", importResult);
        Assert.Contains("plans/imported/p1.md", enReorg, StringComparison.Ordinal);

        List<ContextConflictFile> conflicts =
        [
            new ContextConflictFile
            {
                RelativePath = "STATE.md",
                BaseContent = "base",
                OursContent = "ours",
                TheirsContent = "theirs",
            },
            new ContextConflictFile
            {
                RelativePath = "notes/same-base.md",
                BaseContent = "same",
                OursContent = "same",
                TheirsContent = "changed",
            },
        ];
        string zhMerge = zhBuilder.BuildContextConflictMergePrompt("Projects/Demo", @"D:\DEV\Demo", conflicts);
        Assert.Contains("STATE.md", zhMerge, StringComparison.Ordinal);
        Assert.Contains("--- BASE ---", zhMerge, StringComparison.Ordinal);
        Assert.Contains("--- OURS (Local) ---", zhMerge, StringComparison.Ordinal);
        Assert.Single(zhMerge.Split("--- BASE ---", StringSplitOptions.None).Skip(1));

        // 超过总 Token 预算的多冲突文件必须按预算截断并仅列路径交由按需读取。
        List<ContextConflictFile> manyConflicts =
        [
            .. Enumerable.Range(1, 10).Select(i => new ContextConflictFile
            {
                RelativePath = $"notes/c{i}.md",
                BaseContent = new string('B', 4000),
                OursContent = new string('O', 4000),
                TheirsContent = new string('T', 4000),
            }),
        ];
        string budgetedMerge = enBuilder.BuildContextConflictMergePrompt("Projects/Demo", @"D:\DEV\Demo", manyConflicts);
        Assert.Contains("omitted for token budget", budgetedMerge, StringComparison.Ordinal);
        Assert.Contains("notes/c10.md", budgetedMerge, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamJsonAgentSession_RealSubprocess_StreamsMultiTurnAndSetsHeadlessChildEnv()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string scriptPath = Path.Combine(_sandboxDir, "mock-stream-agent.ps1");
        const string MOCK_SCRIPT =
            "$turn = 0\n" +
            "$envFlag = $env:INVER_HEADLESS_CHILD\n" +
            "$joinedArgs = ($args -join ' ')\n" +
            "while ($null -ne ($line = [Console]::In.ReadLine())) {\n" +
            "    if ([string]::IsNullOrWhiteSpace($line)) { continue }\n" +
            "    $turn++\n" +
            "    $isAgyInput = $line.Contains('\"event\":\"user\"')\n" +
            "    $hasP = ($args -contains '-p')\n" +
            "    if ($turn -eq 1) {\n" +
            "        Write-Output '{\"event\":\"init\",\"conversation_id\":\"conv-live-01\"}'\n" +
            "    }\n" +
            "    Write-Output (\"{\" + '\"event\":\"step_update\",\"step_update\":{\"conversation_id\":\"conv-live-01\",\"state\":\"ACTIVE\",\"step_type\":\"agent_response\",\"text_delta\":\"turn=' + $turn + ';child=' + $envFlag + ';agy=' + $isAgyInput + ';hasP=' + $hasP + '\"}}')\n" +
            "    Write-Output '{\"event\":\"result\",\"result\":{\"conversation_id\":\"conv-live-01\",\"status\":\"SUCCESS\",\"response\":\"ok\"}}'\n" +
            "}\n";
        await File.WriteAllTextAsync(scriptPath, MOCK_SCRIPT, Utf8NoBom);

        string pwshPath = AgentExecutableLocator.FindInPath("pwsh")
            ?? AgentExecutableLocator.FindInPath("powershell")
            ?? throw new InvalidOperationException("找不到 PowerShell 可执行文件以运行模拟无头子进程测试。");

        AntigravityAgentRunner runner = new();
        await using IAgentSession session = await runner.StartSessionAsync(new AgentSessionRequest
        {
            WorkingDirectory = _sandboxDir,
            ProjectId = "demo-1",
            Workflow = AgentWorkflowKind.InitLightweight,
            ExecutableOverride = pwshPath,
            CustomLeadingArguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath],
        });

        List<AgentStreamEvent> turn1 = [];
        await foreach (AgentStreamEvent evt in session.SendTurnAsync("First question"))
        {
            turn1.Add(evt);
        }

        Assert.Equal("conv-live-01", session.SessionId);
        Assert.Contains(turn1, e => e.Kind == AgentEventKind.AssistantTextDelta && e.Text == "turn=1;child=1;agy=True;hasP=False");
        Assert.Contains(turn1, e => e.Kind == AgentEventKind.TurnCompleted);

        List<AgentStreamEvent> turn2 = [];
        await foreach (AgentStreamEvent evt in session.SendTurnAsync("Second answer"))
        {
            turn2.Add(evt);
        }

        Assert.Contains(turn2, e => e.Kind == AgentEventKind.AssistantTextDelta && e.Text == "turn=2;child=1;agy=True;hasP=False");

        // 同时验证 ClaudeCodeAgentRunner 发送 type=user 信封且携带 -p 与 --permission-mode dontAsk。
        string claudeMockPath = Path.Combine(_sandboxDir, "mock-claude-agent.ps1");
        const string CLAUDE_MOCK =
            "$joinedArgs = ($args -join ' ')\n" +
            "while ($null -ne ($line = [Console]::In.ReadLine())) {\n" +
            "    if ([string]::IsNullOrWhiteSpace($line)) { continue }\n" +
            "    $isClaudeInput = $line.Contains('\"type\":\"user\"')\n" +
            "    $hasP = ($args -contains '-p')\n" +
            "    $hasDontAsk = $joinedArgs.Contains('--permission-mode dontAsk')\n" +
            "    Write-Output '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"sess-claude-01\"}'\n" +
            "    Write-Output (\"{\" + '\"type\":\"assistant\",\"session_id\":\"sess-claude-01\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"claude=' + $isClaudeInput + ';hasP=' + $hasP + ';dontAsk=' + $hasDontAsk + '\"}]}}')\n" +
            "    Write-Output '{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"sess-claude-01\",\"is_error\":false}'\n" +
            "}\n";
        await File.WriteAllTextAsync(claudeMockPath, CLAUDE_MOCK, Utf8NoBom);

        ClaudeCodeAgentRunner claudeRunner = new();
        await using IAgentSession claudeSession = await claudeRunner.StartSessionAsync(new AgentSessionRequest
        {
            WorkingDirectory = _sandboxDir,
            ProjectId = "demo-claude",
            Workflow = AgentWorkflowKind.InitLightweight,
            ExecutableOverride = pwshPath,
            CustomLeadingArguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", claudeMockPath],
        });

        List<AgentStreamEvent> claudeTurn1 = [];
        await foreach (AgentStreamEvent evt in claudeSession.SendTurnAsync("Hello Claude"))
        {
            claudeTurn1.Add(evt);
        }

        Assert.Equal("sess-claude-01", claudeSession.SessionId);
        Assert.Contains(claudeTurn1, e => e.Kind == AgentEventKind.AssistantMessage && e.Text == "claude=True;hasP=True;dontAsk=True");
        Assert.Contains(claudeTurn1, e => e.Kind == AgentEventKind.TurnCompleted);
    }

    [Fact]
    public async Task CodexAgentSession_RealSubprocess_CapturesThreadIdAndResumesOnSecondTurn()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string scriptPath = Path.Combine(_sandboxDir, "mock-codex-agent.ps1");
        const string MOCK_SCRIPT =
            "$stdinText = [Console]::In.ReadToEnd()\n" +
            "$joinedArgs = ($args -join ' ')\n" +
            "$childFlag = $env:INVER_HEADLESS_CHILD\n" +
            "if ($joinedArgs -like '*resume thr-codex-99*') {\n" +
            "    Write-Output (\"{\" + '\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"resumed;child=' + $childFlag + '\"}}')\n" +
            "    Write-Output '{\"type\":\"turn.completed\"}'\n" +
            "} else {\n" +
            "    Write-Output '{\"type\":\"thread.started\",\"thread_id\":\"thr-codex-99\"}'\n" +
            "    Write-Output (\"{\" + '\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"initial;child=' + $childFlag + '\"}}')\n" +
            "    Write-Output '{\"type\":\"turn.completed\"}'\n" +
            "}\n";
        await File.WriteAllTextAsync(scriptPath, MOCK_SCRIPT, Utf8NoBom);

        string pwshPath = AgentExecutableLocator.FindInPath("pwsh")
            ?? AgentExecutableLocator.FindInPath("powershell")
            ?? throw new InvalidOperationException("找不到 PowerShell 可执行文件以运行模拟 Codex 子进程测试。");

        CodexAgentRunner runner = new();
        await using IAgentSession session = await runner.StartSessionAsync(new AgentSessionRequest
        {
            WorkingDirectory = _sandboxDir,
            ProjectId = "demo-2",
            Workflow = AgentWorkflowKind.CodeConflictDiagnose,
            ExecutableOverride = pwshPath,
            CustomLeadingArguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath],
        });

        List<AgentStreamEvent> turn1 = [];
        await foreach (AgentStreamEvent evt in session.SendTurnAsync("Diagnose"))
        {
            turn1.Add(evt);
        }

        Assert.Equal("thr-codex-99", session.SessionId);
        Assert.Contains(turn1, e => e.Kind == AgentEventKind.AssistantMessage && e.Text == "initial;child=1");

        List<AgentStreamEvent> turn2 = [];
        await foreach (AgentStreamEvent evt in session.SendTurnAsync("Follow up"))
        {
            turn2.Add(evt);
        }

        Assert.Contains(turn2, e => e.Kind == AgentEventKind.AssistantMessage && e.Text == "resumed;child=1");
    }

    [Fact]
    public async Task StreamJsonAgentSession_DisposeAsync_CompletesUnderDeadlockProneSyncContextAndKillsHungChild()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string scriptPath = Path.Combine(_sandboxDir, "mock-hung-agent.ps1");
        const string HUNG_SCRIPT =
            "$line = [Console]::In.ReadLine()\n" +
            "Write-Output '{\"event\":\"init\",\"conversation_id\":\"conv-hung-01\"}'\n" +
            "Write-Output '{\"event\":\"result\",\"result\":{\"conversation_id\":\"conv-hung-01\",\"status\":\"SUCCESS\",\"response\":\"ready\"}}'\n" +
            "Start-Sleep -Seconds 30\n";
        await File.WriteAllTextAsync(scriptPath, HUNG_SCRIPT, Utf8NoBom);

        string pwshPath = AgentExecutableLocator.FindInPath("pwsh")
            ?? AgentExecutableLocator.FindInPath("powershell")
            ?? throw new InvalidOperationException("找不到 PowerShell 可执行文件以运行无头子进程回收测试。");

        AntigravityAgentRunner runner = new();
        IAgentSession session = await runner.StartSessionAsync(new AgentSessionRequest
        {
            WorkingDirectory = _sandboxDir,
            ProjectId = "demo-hung",
            Workflow = AgentWorkflowKind.InitLightweight,
            ExecutableOverride = pwshPath,
            CustomLeadingArguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath],
        });

        await foreach (AgentStreamEvent _ in session.SendTurnAsync("ping"))
        {
        }

        // 在禁止回派的 SynchronizationContext 下直接触发 DisposeAsync，验证所有内部 await 均使用 ConfigureAwait(false) 不会死锁。
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Task disposeTask;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new ThrowingPostSynchronizationContext());
            disposeTask = session.DisposeAsync().AsTask();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class ThrowingPostSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => throw new InvalidOperationException("库层 DisposeAsync 不应捕获调用方 SynchronizationContext 回派续体。");
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }
}
