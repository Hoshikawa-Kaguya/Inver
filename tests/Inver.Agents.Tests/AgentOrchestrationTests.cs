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
            "while ($null -ne ($line = [Console]::In.ReadLine())) {\n" +
            "    if ([string]::IsNullOrWhiteSpace($line)) { continue }\n" +
            "    $turn++\n" +
            "    if ($turn -eq 1) {\n" +
            "        Write-Output '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"sess-live-01\"}'\n" +
            "    }\n" +
            "    Write-Output (\"{\" + '\"type\":\"assistant\",\"session_id\":\"sess-live-01\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"turn=' + $turn + ';child=' + $envFlag + '\"}]}}')\n" +
            "    Write-Output '{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"sess-live-01\",\"is_error\":false}'\n" +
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

        Assert.Equal("sess-live-01", session.SessionId);
        Assert.Contains(turn1, e => e.Kind == AgentEventKind.AssistantMessage && e.Text == "turn=1;child=1");
        Assert.Contains(turn1, e => e.Kind == AgentEventKind.TurnCompleted);

        List<AgentStreamEvent> turn2 = [];
        await foreach (AgentStreamEvent evt in session.SendTurnAsync("Second answer"))
        {
            turn2.Add(evt);
        }

        Assert.Contains(turn2, e => e.Kind == AgentEventKind.AssistantMessage && e.Text == "turn=2;child=1");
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

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }
}
