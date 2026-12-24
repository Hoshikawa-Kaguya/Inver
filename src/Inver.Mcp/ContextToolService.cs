using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Security;

namespace Inver.Mcp;

/// <summary>
/// 实现 Inver MCP Server 暴露的全部 13 个工程上下文治理工具，并在服务端强制执行目录规范、防泄漏扫描与阶段证据收尾约束。
/// </summary>
public sealed class ContextToolService
{
    private const int DEFAULT_MAX_SEARCH_RESULTS = 30;
    private const int MAX_ALLOWED_SEARCH_RESULTS = 100;
    private const int MAX_SEARCH_SNIPPET_CHARS = 200;
    private const int DEFAULT_MAX_READ_LINES = 400;
    private const int MAX_READ_CHARS = 32_768;
    private const int MAX_BOOTSTRAP_STATE_CHARS = 12_000;

    private static readonly string[] ActiveBootstrapCategories =
    [
        ContextSpaceLayout.PLANS_DIR_NAME,
        ContextSpaceLayout.NOTES_DIR_NAME,
        ContextSpaceLayout.EVIDENCE_DIR_NAME,
    ];

    private static readonly HashSet<string> AllowedListCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        ContextSpaceLayout.PLANS_DIR_NAME,
        ContextSpaceLayout.NOTES_DIR_NAME,
        ContextSpaceLayout.ARCHIVE_DIR_NAME,
        ContextSpaceLayout.EVIDENCE_DIR_NAME,
    };

    private static readonly HashSet<string> BlockedReadPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ContextSpaceLayout.SECRETS_DIR_NAME,
        ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME,
        ContextSpaceLayout.SECRETS_LOCAL_DIR_NAME,
    };

    private readonly LocalConfig _config;
    private readonly VaultRepository _vault;
    private readonly ISecretLeakScanner _leakScanner;
    private readonly IProjectSecretSyncHook _secretHook;
    private readonly TuiIpcCoordinator? _tuiCoordinator;
    private readonly string _inverExecutablePath;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 当前工具服务使用的多语言服务实例。
    /// </summary>
    public ILocalizationService Localization => _loc;

    /// <summary>
    /// 初始化 MCP 上下文工具业务服务。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="vault">基准库仓储引擎。</param>
    /// <param name="leakScanner">明文密钥防泄漏扫描器。</param>
    /// <param name="secretHook">加密凭据已知明文加载回调。</param>
    /// <param name="tuiCoordinator">可选的跨进程 TUI 刷新协调器。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="inverExecutablePath">可选的 Inver 可执行文件路径，用于在首次 <c>inver_bootstrap</c> 时按需聚焦或拉起 TUI。</param>
    public ContextToolService(
        LocalConfig config,
        VaultRepository vault,
        ISecretLeakScanner leakScanner,
        IProjectSecretSyncHook secretHook,
        TuiIpcCoordinator? tuiCoordinator = null,
        ILocalizationService? localization = null,
        string? inverExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(leakScanner);
        ArgumentNullException.ThrowIfNull(secretHook);

        _config = config;
        _vault = vault;
        _leakScanner = leakScanner;
        _secretHook = secretHook;
        _tuiCoordinator = tuiCoordinator;
        _loc = localization ?? LocalizationService.Default;
        _inverExecutablePath = string.IsNullOrWhiteSpace(inverExecutablePath) ? "inver" : inverExecutablePath;
    }

    /// <summary>
    /// <c>inver_bootstrap</c>：低 Token 启动复原视图，一次性返回锚点状态、未决同步告警、<c>STATE.md</c>、活跃阶段与活跃目录文件索引。
    /// </summary>
    public async Task<McpToolResult> BootstrapAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        FourWayStatus status = await _vault.InspectFourWayStatusAsync(project, fetchRemotes: false, cancellationToken);

        // 若 MCP 进程启动在非工程目录（如用户主目录），首次 bootstrap 拿到真实工程后异步补发 TUI 聚焦/按需拉起通知。
        if (_tuiCoordinator is not null)
        {
            bool requiresAttention = status.Health != SyncHealth.Aligned || status.StaleEvidenceCount > 0;
            _ = Task.Run(
                () => _tuiCoordinator.EnsureTuiRunningAsync(_config, project.Id, requiresAttention, _inverExecutablePath),
                CancellationToken.None);
        }

        string statePath = Path.Combine(worktreePath, ContextSpaceLayout.STATE_FILE_NAME);
        string stateContent = File.Exists(statePath)
            ? await File.ReadAllTextAsync(statePath, InverFileStore.Utf8NoBom, cancellationToken)
            : string.Empty;
        if (stateContent.Length > MAX_BOOTSTRAP_STATE_CHARS)
        {
            stateContent = stateContent[..MAX_BOOTSTRAP_STATE_CHARS]
                + "\n... (STATE.md truncated; call inver_read for remaining lines)";
        }

        ProjectManifest? manifest = status.Context.Manifest
            ?? await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);

        // 仅展开活跃目录（plans / notes / evidence）并省略空桶；历史归档只返回计数，避免随时间膨胀拖慢低 Token 复原。
        Dictionary<string, List<ContextFileIndexItem>> index = new(StringComparer.OrdinalIgnoreCase);
        foreach (string category in ActiveBootstrapCategories)
        {
            List<ContextFileIndexItem> files = CollectCategoryFiles(worktreePath, category, manifest);
            if (files.Count > 0)
            {
                index[category] = files;
            }
        }

        int archiveCount = CountCategoryFiles(worktreePath, ContextSpaceLayout.ARCHIVE_DIR_NAME);
        List<PhaseEntry> activePhases = manifest?.Phases.Where(p => p.Status == PhaseStatus.Active).ToList() ?? [];
        IReadOnlyList<SecretDescriptor> secrets = ProjectSecretManager.ListSecrets(worktreePath);
        List<string> deviceAlertIds = [.. status.ActiveAlertsForThisDevice.Select(a => a.Id)];
        bool isAligned = status.Health == SyncHealth.Aligned;

        object payload = new
        {
            project = new
            {
                project.Id,
                project.RelPath,
                project.DisplayName,
                project.Branch,
            },
            syncHealth = status.Health.ToString(),
            syncSummary = isAligned ? null : status.Summary,
            recommendedAction = isAligned ? null : status.RecommendedAction,
            pendingRelocation = status.Relocation.IsPending
                ? new
                {
                    sourceRelPath = status.Relocation.SourceRelPath,
                    targetRelPath = project.RelPath,
                    hasConflict = status.Relocation.HasConflict,
                }
                : null,
            isUnbornRepo = status.LocalRepo.IsUnborn ? (bool?)true : null,
            unresolvedAlerts = status.AllUnresolvedAlerts.Count > 0 ? status.AllUnresolvedAlerts : null,
            alertsForThisDeviceIds = deviceAlertIds.Count > 0 ? deviceAlertIds : null,
            anchor = manifest?.Anchor,
            activePhases = activePhases.Count > 0 ? activePhases : null,
            staleEvidenceCount = status.StaleEvidenceCount > 0 ? (int?)status.StaleEvidenceCount : null,
            stateMarkdown = stateContent,
            fileIndex = index.Count > 0 ? index : null,
            archiveCount = archiveCount > 0 ? (int?)archiveCount : null,
            secrets = secrets.Count > 0
                ? secrets.Select(s => new
                {
                    s.Name,
                    s.LocalPlaintextPath,
                    s.IsMaterializedLocally,
                }).ToList()
                : null,
        };

        return McpToolResult.Ok(payload);
    }

    /// <summary>
    /// <c>inver_list</c>：按目录类别列出工程上下文中的受管文件索引。
    /// </summary>
    public async Task<McpToolResult> ListFilesAsync(
        string projectPath,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        (_, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);

        if (!string.IsNullOrWhiteSpace(category))
        {
            string cleanCategory = category.Trim().ToLowerInvariant();
            if (!AllowedListCategories.Contains(cleanCategory))
            {
                return McpToolResult.Fail($"不支持的目录分类: {category}（仅支持 plans、notes、archive、evidence）");
            }

            return McpToolResult.Ok(new
            {
                category = cleanCategory,
                files = CollectCategoryFiles(worktreePath, cleanCategory, manifest),
            });
        }

        Dictionary<string, List<ContextFileIndexItem>> all = new(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in AllowedListCategories)
        {
            all[dir] = CollectCategoryFiles(worktreePath, dir, manifest);
        }

        return McpToolResult.Ok(new { categories = all });
    }

    /// <summary>
    /// <c>inver_read</c>：按相对路径读取指定文档，支持行号范围分片读取，严禁越界或读取凭据明文目录。
    /// </summary>
    public async Task<McpToolResult> ReadFileAsync(
        string projectPath,
        string relativePath,
        int? startLine = null,
        int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        (_, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalized = RelativePathNormalizer.NormalizeRelativePath(relativePath);
        string topSegment = normalized.Split('/')[0];

        if (BlockedReadPrefixes.Contains(topSegment))
        {
            return McpToolResult.Fail(_loc.GetString("mcp.read_secret_blocked"));
        }

        string fullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalized);
        if (!File.Exists(fullPath))
        {
            return McpToolResult.Fail($"上下文文件不存在: {normalized}");
        }

        string[] allLines = await File.ReadAllLinesAsync(fullPath, InverFileStore.Utf8NoBom, cancellationToken);
        int totalLines = allLines.Length;
        if (totalLines == 0)
        {
            return McpToolResult.Ok(new
            {
                path = normalized,
                totalLines = 0,
                startLine = 0,
                endLine = 0,
                content = string.Empty,
            });
        }

        int from = Math.Max(1, startLine ?? 1);
        int requestedTo = endLine ?? Math.Min(totalLines, from + DEFAULT_MAX_READ_LINES - 1);
        int to = Math.Min(totalLines, requestedTo);
        bool truncated = endLine is null && to < totalLines;

        if (from > to)
        {
            return McpToolResult.Ok(new
            {
                path = normalized,
                totalLines,
                startLine = from,
                endLine = to,
                content = string.Empty,
            });
        }

        List<string> selectedLines = new(to - from + 1);
        int accumulatedChars = 0;
        int actualTo = from - 1;
        for (int lineIdx = from - 1; lineIdx < to; lineIdx++)
        {
            string line = allLines[lineIdx];
            int addition = line.Length + (selectedLines.Count > 0 ? 1 : 0);
            if (selectedLines.Count > 0 && accumulatedChars + addition > MAX_READ_CHARS)
            {
                truncated = true;
                break;
            }

            selectedLines.Add(line);
            accumulatedChars += addition;
            actualTo = lineIdx + 1;
        }

        return McpToolResult.Ok(new
        {
            path = normalized,
            totalLines,
            startLine = from,
            endLine = actualTo,
            truncated = truncated ? (bool?)true : null,
            nextStartLine = truncated && actualTo < totalLines ? (int?)(actualTo + 1) : null,
            content = string.Join('\n', selectedLines),
        });
    }

    /// <summary>
    /// <c>inver_write</c>：创建或更新 <c>STATE.md</c>、<c>plans/*</c> 或 <c>notes/*</c>，写入前硬性执行密钥防泄漏拦截与行数告警。
    /// </summary>
    public async Task<McpToolResult> WriteFileAsync(
        string projectPath,
        string relativePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalized = RelativePathNormalizer.NormalizeRelativePath(relativePath);

        if (!IsWritableDurablePath(normalized))
        {
            return McpToolResult.Fail(
                $"inver_write 仅允许写入 {ContextSpaceLayout.STATE_FILE_NAME}、{ContextSpaceLayout.PLANS_DIR_NAME}/* 或 {ContextSpaceLayout.NOTES_DIR_NAME}/*；活跃证据请用 inver_evidence_register。");
        }

        ProjectManifest? existingManifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        IReadOnlyList<KnownSecretEntry> knownEntries = await _secretHook.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken);
        IReadOnlyList<SecretLeakFinding> rawLeaks = _leakScanner.ScanContent(normalized, content, knownEntries);
        IReadOnlyList<SecretLeakFinding> leaks = LeakExemptionMatcher.FilterFindings(rawLeaks, existingManifest?.LeakExemptions);
        if (leaks.Count > 0)
        {
            return McpToolResult.Fail(new
            {
                error = _loc.GetString("mcp.write_leak_blocked"),
                findings = leaks,
            });
        }

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        string fullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalized);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string normalizedContent = NormalizeLfWithTrailingNewline(content);
        await File.WriteAllTextAsync(fullPath, normalizedContent, InverFileStore.Utf8NoBom, cancellationToken);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        int lineCount = CountLines(normalizedContent);
        string? warning = string.Equals(normalized, ContextSpaceLayout.STATE_FILE_NAME, StringComparison.OrdinalIgnoreCase)
            && lineCount > _config.Limits.MaxStateLines
            ? _loc.Format("mcp.state_line_warning", ContextSpaceLayout.STATE_FILE_NAME, lineCount, _config.Limits.MaxStateLines)
            : null;

        return McpToolResult.Ok(new
        {
            path = normalized,
            lineCount,
            warning,
        });
    }

    /// <summary>
    /// <c>inver_search</c>：在当前工程的持久上下文文档内执行关键词全文检索（自动排除凭据与临时目录）。
    /// </summary>
    public async Task<McpToolResult> SearchAsync(
        string projectPath,
        string query,
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return McpToolResult.Fail("检索关键词不能为空。");
        }

        (_, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        int limit = Math.Clamp(maxResults ?? DEFAULT_MAX_SEARCH_RESULTS, 1, MAX_ALLOWED_SEARCH_RESULTS);

        List<object> matches = [];
        List<string> candidateFiles = CollectSearchableFiles(worktreePath);

        foreach (string fullPath in candidateFiles)
        {
            if (matches.Count >= limit)
            {
                break;
            }

            string relPath = RelativePathNormalizer.ToRelativePath(worktreePath, fullPath);
            int lineNumber = 0;

            using StreamReader reader = new(fullPath, InverFileStore.Utf8NoBom);
            while (await reader.ReadLineAsync(cancellationToken) is string line)
            {
                lineNumber++;
                if (!line.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matches.Add(new
                {
                    path = relPath,
                    line = lineNumber,
                    snippet = BuildFocusedSnippet(line, query),
                });

                if (matches.Count >= limit)
                {
                    break;
                }
            }
        }

        return McpToolResult.Ok(new
        {
            query,
            matchCount = matches.Count,
            matches,
        });
    }

    /// <summary>
    /// <c>inver_archive</c>：将已完结的计划或笔记移动至 <c>archive/</c> 目录。
    /// </summary>
    public async Task<McpToolResult> ArchiveFileAsync(
        string projectPath,
        string sourceRelativePath,
        CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalizedSource = RelativePathNormalizer.NormalizeRelativePath(sourceRelativePath);

        bool canArchive = normalizedSource.StartsWith(ContextSpaceLayout.PLANS_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase)
            || normalizedSource.StartsWith(ContextSpaceLayout.NOTES_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase);
        if (!canArchive)
        {
            return McpToolResult.Fail("仅允许归档 plans/ 或 notes/ 下的文档。");
        }

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        string sourceFull = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedSource);
        if (!File.Exists(sourceFull))
        {
            return McpToolResult.Fail($"待归档文件不存在: {normalizedSource}");
        }

        string targetRelative = $"{ContextSpaceLayout.ARCHIVE_DIR_NAME}/{normalizedSource}";
        string targetFull = ContextSpaceLayout.ResolveSafePath(worktreePath, targetRelative);
        string? targetDir = Path.GetDirectoryName(targetFull);
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        File.Move(sourceFull, targetFull, overwrite: true);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            archivedFrom = normalizedSource,
            archivedTo = targetRelative,
        });
    }

    /// <summary>
    /// <c>inver_phase_update</c>：新增或更新当前工程的开发阶段定义。
    /// </summary>
    public async Task<McpToolResult> UpdatePhaseAsync(
        string projectPath,
        string phaseId,
        string title,
        PhaseStatus status = PhaseStatus.Active,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(phaseId))
        {
            return McpToolResult.Fail("阶段 ID（phaseId）不能为空。");
        }

        if (status != PhaseStatus.Active)
        {
            return McpToolResult.Fail("关闭或归档阶段请调用 inver_phase_close，以触发活跃证据收尾校验。");
        }

        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest manifest = await LoadOrCreateManifestAsync(project, worktreePath, cancellationToken);
        string cleanId = phaseId.Trim();
        PhaseEntry? existing = manifest.Phases.FirstOrDefault(p => string.Equals(p.Id, cleanId, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Title = string.IsNullOrWhiteSpace(title) ? existing.Title : title.Trim();
            existing.Status = PhaseStatus.Active;
            existing.ClosedAtUtc = null;
        }
        else
        {
            manifest.Phases.Add(new PhaseEntry
            {
                Id = cleanId,
                Title = string.IsNullOrWhiteSpace(title) ? cleanId : title.Trim(),
                Status = PhaseStatus.Active,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });
        }

        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            phaseId = cleanId,
            title = existing is not null ? existing.Title : (string.IsNullOrWhiteSpace(title) ? cleanId : title.Trim()),
            status = PhaseStatus.Active.ToString(),
        });
    }

    /// <summary>
    /// <c>inver_phase_close</c>：关闭指定阶段并硬性校验该阶段下是否仍有未清理或未降级的活跃证据。
    /// </summary>
    public async Task<McpToolResult> ClosePhaseAsync(
        string projectPath,
        string phaseId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(phaseId))
        {
            return McpToolResult.Fail("阶段 ID（phaseId）不能为空。");
        }

        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest manifest = await LoadOrCreateManifestAsync(project, worktreePath, cancellationToken);
        string cleanId = phaseId.Trim();
        PhaseEntry? phase = manifest.Phases.FirstOrDefault(p => string.Equals(p.Id, cleanId, StringComparison.OrdinalIgnoreCase));
        if (phase is null)
        {
            return McpToolResult.Fail($"未找到阶段定义: {cleanId}");
        }

        List<EvidenceEntry> lingering =
        [
            .. manifest.Evidence.Where(item => string.Equals(item.PhaseId, cleanId, StringComparison.OrdinalIgnoreCase)),
        ];

        if (lingering.Count > 0)
        {
            return McpToolResult.Fail(new
            {
                error = _loc.Format("mcp.phase_close_blocked", cleanId, lingering.Count),
                actionRequired = _loc.GetString("mcp.phase_close_action"),
                pendingEvidence = lingering,
            });
        }

        phase.Status = PhaseStatus.Completed;
        phase.ClosedAtUtc = DateTimeOffset.UtcNow;
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            phaseId = cleanId,
            status = phase.Status.ToString(),
            closedAtUtc = phase.ClosedAtUtc,
        });
    }

    /// <summary>
    /// <c>inver_evidence_register</c>：写入或登记跨机活跃证据文件，强制校验所属阶段、单文件/总目录体积上限与密钥防泄漏。
    /// </summary>
    public async Task<McpToolResult> RegisterEvidenceAsync(
        string projectPath,
        string relativePath,
        string phaseId,
        string purpose,
        string? content = null,
        string? sourceFilePath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(phaseId))
        {
            return McpToolResult.Fail("登记活跃证据必须声明所属的活跃阶段 ID（phaseId）。");
        }

        if (string.IsNullOrWhiteSpace(purpose))
        {
            return McpToolResult.Fail("登记活跃证据必须说明用途（purpose）。");
        }

        if (content is null && string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return McpToolResult.Fail("必须提供 content 文本内容或 sourceFilePath 源文件路径。");
        }

        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalizedRel = EnsureEvidencePrefix(relativePath);

        byte[] payloadBytes;
        if (!string.IsNullOrWhiteSpace(sourceFilePath))
        {
            if (!File.Exists(sourceFilePath))
            {
                return McpToolResult.Fail($"源文件不存在: {sourceFilePath}");
            }

            FileInfo sourceInfo = new(sourceFilePath);
            if (sourceInfo.Length > _config.Limits.MaxEvidenceFileBytes)
            {
                return McpToolResult.Fail(
                    $"文件体积（{sourceInfo.Length} B）超过单活跃证据上限（{_config.Limits.MaxEvidenceFileBytes} B），请改放本机 scratch/ 目录。");
            }

            payloadBytes = await File.ReadAllBytesAsync(sourceFilePath, cancellationToken);
        }
        else
        {
            payloadBytes = InverFileStore.Utf8NoBom.GetBytes(NormalizeLfWithTrailingNewline(content!)); // SAFE: 上方已排除两者皆空。
        }

        if (payloadBytes.Length > _config.Limits.MaxEvidenceFileBytes)
        {
            return McpToolResult.Fail(
                $"内容体积（{payloadBytes.Length} B）超过单活跃证据上限（{_config.Limits.MaxEvidenceFileBytes} B），请改放本机 scratch/ 目录。");
        }

        if (!ContainsNullByte(payloadBytes))
        {
            ProjectManifest? existingManifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
            IReadOnlyList<KnownSecretEntry> knownEntries = await _secretHook.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken);
            IReadOnlyList<SecretLeakFinding> rawLeaks = _leakScanner.ScanContent(
                normalizedRel,
                InverFileStore.Utf8NoBom.GetString(payloadBytes),
                knownEntries);
            IReadOnlyList<SecretLeakFinding> leaks = LeakExemptionMatcher.FilterFindings(rawLeaks, existingManifest?.LeakExemptions);
            if (leaks.Count > 0)
            {
                return McpToolResult.Fail(new
                {
                    error = _loc.GetString("mcp.evidence_leak_blocked"),
                    findings = leaks,
                });
            }
        }

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest manifest = await LoadOrCreateManifestAsync(project, worktreePath, cancellationToken);
        string cleanPhaseId = phaseId.Trim();
        PhaseEntry? phase = manifest.Phases.FirstOrDefault(p => string.Equals(p.Id, cleanPhaseId, StringComparison.OrdinalIgnoreCase));
        if (phase is null || phase.Status != PhaseStatus.Active)
        {
            return McpToolResult.Fail($"活跃证据必须绑定到已存在且处于 Active 状态的阶段（当前传入: {cleanPhaseId}），请先调用 inver_phase_update。");
        }

        string fullTarget = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
        long existingTotal = CalculateDirectoryBytes(Path.Combine(worktreePath, ContextSpaceLayout.EVIDENCE_DIR_NAME), excludeFullPath: fullTarget);
        if (existingTotal + payloadBytes.Length > _config.Limits.MaxEvidenceTotalBytes)
        {
            return McpToolResult.Fail(
                $"写入后活跃证据总体积将达到 {existingTotal + payloadBytes.Length} B，超过工程总上限（{_config.Limits.MaxEvidenceTotalBytes} B）；请先降级或清理旧证据。");
        }

        string? parent = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await File.WriteAllBytesAsync(fullTarget, payloadBytes, cancellationToken);

        EvidenceEntry? existingEntry = manifest.Evidence.FirstOrDefault(item =>
            RelativePathNormalizer.AreEquivalent(item.Path, normalizedRel));
        if (existingEntry is not null)
        {
            existingEntry.PhaseId = cleanPhaseId;
            existingEntry.Purpose = purpose.Trim();
            existingEntry.AddedAtUtc = DateTimeOffset.UtcNow;
        }
        else
        {
            manifest.Evidence.Add(new EvidenceEntry
            {
                Path = normalizedRel,
                PhaseId = cleanPhaseId,
                Purpose = purpose.Trim(),
                AddedAtUtc = DateTimeOffset.UtcNow,
            });
        }

        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            path = normalizedRel,
            phaseId = cleanPhaseId,
            sizeBytes = payloadBytes.Length,
        });
    }

    /// <summary>
    /// <c>inver_evidence_demote</c>：将指定活跃证据降级移入本机 <c>scratch/</c> 目录（退出跨机同步但保留本机现场）。
    /// </summary>
    public async Task<McpToolResult> DemoteEvidenceAsync(
        string projectPath,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalizedRel = EnsureEvidencePrefix(relativePath);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        string sourceFull = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
        if (!File.Exists(sourceFull))
        {
            return McpToolResult.Fail($"活跃证据文件不存在: {normalizedRel}");
        }

        string subPath = normalizedRel[(ContextSpaceLayout.EVIDENCE_DIR_NAME.Length + 1)..];
        string scratchRel = $"{ContextSpaceLayout.SCRATCH_DIR_NAME}/demoted/{subPath}";
        string scratchFull = ContextSpaceLayout.ResolveSafePath(worktreePath, scratchRel);
        string? scratchDir = Path.GetDirectoryName(scratchFull);
        if (!string.IsNullOrEmpty(scratchDir))
        {
            Directory.CreateDirectory(scratchDir);
        }

        File.Move(sourceFull, scratchFull, overwrite: true);

        ProjectManifest manifest = await LoadOrCreateManifestAsync(project, worktreePath, cancellationToken);
        _ = manifest.Evidence.RemoveAll(item => RelativePathNormalizer.AreEquivalent(item.Path, normalizedRel));
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            demotedFrom = normalizedRel,
            localScratchPath = scratchFull,
        });
    }

    /// <summary>
    /// <c>inver_evidence_clean</c>：删除不再需要的活跃证据文件并移除台账项。
    /// </summary>
    public async Task<McpToolResult> CleanEvidenceAsync(
        string projectPath,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        string normalizedRel = EnsureEvidencePrefix(relativePath);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        string fullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
        bool deletedFile = false;
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
            deletedFile = true;
        }

        ProjectManifest manifest = await LoadOrCreateManifestAsync(project, worktreePath, cancellationToken);
        int removedEntries = manifest.Evidence.RemoveAll(item => RelativePathNormalizer.AreEquivalent(item.Path, normalizedRel));
        if (removedEntries > 0)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        _tuiCoordinator?.NotifyRefreshInBackground(project.Id);

        return McpToolResult.Ok(new
        {
            path = normalizedRel,
            deletedFile,
            removedManifestEntries = removedEntries,
        });
    }

    /// <summary>
    /// <c>inver_secret_list</c>：仅列出当前工程已登记加密凭据的名称与本机解密隔离路径，绝不输出任何明文内容。
    /// </summary>
    public async Task<McpToolResult> ListSecretsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, string worktreePath) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        IReadOnlyList<SecretDescriptor> list = ProjectSecretManager.ListSecrets(worktreePath);

        return McpToolResult.Ok(new
        {
            projectId = project.Id,
            relPath = project.RelPath,
            note = _loc.GetString("mcp.secret_list_note"),
            secrets = list.Select(item => new
            {
                item.Name,
                item.LocalPlaintextPath,
                item.IsMaterializedLocally,
                item.CipherSizeBytes,
                item.UpdatedAtUtc,
            }).ToList(),
        });
    }

    /// <summary>
    /// <c>inver_sync_status</c>：只读返回当前受管工程的四方同步健康状态、锚点信息、过期证据数与未决同步告警。
    /// </summary>
    public async Task<McpToolResult> GetSyncStatusAsync(
        string projectPath,
        bool fetchRemotes = false,
        CancellationToken cancellationToken = default)
    {
        (ManagedProjectEntry project, _) = await ResolveContextSpaceAsync(projectPath, cancellationToken);
        FourWayStatus status = await _vault.InspectFourWayStatusAsync(project, fetchRemotes, cancellationToken);

        return McpToolResult.Ok(new
        {
            projectId = project.Id,
            relPath = project.RelPath,
            health = status.Health.ToString(),
            summary = status.Summary,
            recommendedAction = status.RecommendedAction,
            localRepo = new
            {
                status.LocalRepo.Branch,
                status.LocalRepo.IsUnborn,
                status.LocalRepo.ShortSha,
                status.LocalRepo.IsDirty,
                status.LocalRepo.AheadCount,
                status.LocalRepo.BehindCount,
            },
            relocation = status.Relocation.IsPending
                ? new
                {
                    sourceRelPath = status.Relocation.SourceRelPath,
                    targetRelPath = project.RelPath,
                    hasConflict = status.Relocation.HasConflict,
                }
                : null,
            anchor = status.Context.Manifest?.Anchor,
            staleEvidenceCount = status.StaleEvidenceCount,
            unresolvedAlerts = status.AllUnresolvedAlerts,
        });
    }

    /// <summary>
    /// 根据传入的工作目录路径（支持受管工程根目录或其任意子目录）定位对应的受管工程注册项。
    /// </summary>
    public async Task<ManagedProjectEntry?> TryMatchProjectByPathAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        string normalizedTarget;
        try
        {
            normalizedTarget = RelativePathNormalizer.ToRelativePath(_config.DevRoot, workingDirectory);
        }
        catch (ArgumentException)
        {
            return null;
        }

        VaultRegistry registry = await _vault.LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry? directMatch = registry.Projects
            .Where(entry => !entry.Archived)
            .Where(entry =>
                RelativePathNormalizer.AreEquivalent(entry.RelPath, normalizedTarget)
                || normalizedTarget.StartsWith(entry.RelPath + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.RelPath.Length)
            .FirstOrDefault();
        if (directMatch is not null)
        {
            return directMatch;
        }

        // 若本机尚未执行显式同步搬迁、Agent 仍从旧目录启动，回退迁移历史 relocations.json 识别该工程以便输出待迁移门禁提示。
        ProjectRelocationHistory history = await _vault.LoadRelocationHistoryAsync(cancellationToken);
        (ManagedProjectEntry Project, string MatchedHistoricalRelPath)? historicalMatch =
            history.FindActiveProjectByHistoricalPath(normalizedTarget, registry.Projects);
        return historicalMatch?.Project;
    }

    private async Task<(ManagedProjectEntry Project, string WorktreePath)> ResolveContextSpaceAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        ManagedProjectEntry? project = await TryResolveFromLocalRegistryAsync(projectPath, cancellationToken);
        if (project is null && !_vault.IsLocalOnlyMode)
        {
            // 本机工程注册表未命中时按需回源同步一次基准远端 meta，避免遗漏其他设备新纳管的工程。
            _ = await _vault.TrySyncMetaWithRemoteAsync(
                networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                pushIfAhead: true,
                cancellationToken: cancellationToken);
            project = await TryResolveFromLocalRegistryAsync(projectPath, cancellationToken);
        }

        if (project is null)
        {
            throw new KeyNotFoundException($"路径不属于任何已纳管的受管工程: {projectPath}");
        }

        string worktreePath = _vault.Paths.GetProjectWorktreePath(project.Id);
        if (!Directory.Exists(worktreePath))
        {
            throw new InvalidOperationException(
                $"工程 {project.RelPath} 尚未在本机初始化或挂载上下文工作树，请先执行 `inver pull` 或 `inver project blank`。");
        }

        return (project, worktreePath);
    }

    private async Task<ManagedProjectEntry?> TryResolveFromLocalRegistryAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        ManagedProjectEntry? project = await TryMatchProjectByPathAsync(projectPath, cancellationToken);
        if (project is not null)
        {
            return project;
        }

        VaultRegistry registry = await _vault.LoadRegistryAsync(cancellationToken);
        return registry.FindById(projectPath);
    }

    private static async Task<ProjectManifest> LoadOrCreateManifestAsync(
        ManagedProjectEntry project,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        return await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                SchemaVersion = ProjectManifest.CURRENT_SCHEMA_VERSION,
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };
    }

    private static List<ContextFileIndexItem> CollectCategoryFiles(
        string worktreePath,
        string categoryDirName,
        ProjectManifest? manifest)
    {
        string fullDir = Path.Combine(worktreePath, categoryDirName);
        if (!Directory.Exists(fullDir))
        {
            return [];
        }

        Dictionary<string, EvidenceEntry> evidenceByPath = manifest?.Evidence
            .ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, EvidenceEntry>(StringComparer.OrdinalIgnoreCase);

        List<ContextFileIndexItem> items = [];
        foreach (string filePath in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(filePath), ".gitkeep", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relPath = RelativePathNormalizer.ToRelativePath(worktreePath, filePath);
            FileInfo info = new(filePath);
            _ = evidenceByPath.TryGetValue(relPath, out EvidenceEntry? evidenceEntry);

            DateTime utc = info.LastWriteTimeUtc;
            items.Add(new ContextFileIndexItem
            {
                Path = relPath,
                SizeBytes = info.Length,
                UpdatedAtUtc = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero),
                Title = TryExtractFirstHeading(filePath),
                PhaseId = evidenceEntry?.PhaseId,
                Purpose = evidenceEntry?.Purpose,
            });
        }

        items.Sort((left, right) => string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase));
        return items;
    }

    private static int CountCategoryFiles(string worktreePath, string categoryDirName)
    {
        string fullDir = Path.Combine(worktreePath, categoryDirName);
        if (!Directory.Exists(fullDir))
        {
            return 0;
        }

        int count = 0;
        foreach (string filePath in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
        {
            if (!string.Equals(Path.GetFileName(filePath), ".gitkeep", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    private static string BuildFocusedSnippet(string line, string query)
    {
        string trimmed = line.Trim();
        if (trimmed.Length <= MAX_SEARCH_SNIPPET_CHARS)
        {
            return trimmed;
        }

        int matchIndex = trimmed.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (matchIndex < 0)
        {
            return trimmed[..MAX_SEARCH_SNIPPET_CHARS] + "...";
        }

        int half = MAX_SEARCH_SNIPPET_CHARS / 2;
        int start = Math.Max(0, matchIndex - half);
        int length = Math.Min(MAX_SEARCH_SNIPPET_CHARS, trimmed.Length - start);
        string core = trimmed.Substring(start, length);
        string prefix = start > 0 ? "..." : string.Empty;
        string suffix = start + length < trimmed.Length ? "..." : string.Empty;
        return $"{prefix}{core}{suffix}";
    }

    private static List<string> CollectSearchableFiles(string worktreePath)
    {
        List<string> results = [];
        string statePath = Path.Combine(worktreePath, ContextSpaceLayout.STATE_FILE_NAME);
        if (File.Exists(statePath))
        {
            results.Add(statePath);
        }

        string[] searchableDirs =
        [
            ContextSpaceLayout.PLANS_DIR_NAME,
            ContextSpaceLayout.NOTES_DIR_NAME,
            ContextSpaceLayout.ARCHIVE_DIR_NAME,
        ];

        foreach (string dirName in searchableDirs)
        {
            string fullDir = Path.Combine(worktreePath, dirName);
            if (!Directory.Exists(fullDir))
            {
                continue;
            }

            foreach (string filePath in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
            {
                if (!string.Equals(Path.GetFileName(filePath), ".gitkeep", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(filePath);
                }
            }
        }

        return results;
    }

    private static string? TryExtractFirstHeading(string filePath)
    {
        if (!filePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            using StreamReader reader = new(filePath, InverFileStore.Utf8NoBom);
            for (int checkedLines = 0; checkedLines < 10; checkedLines++)
            {
                string? line = reader.ReadLine();
                if (line is null)
                {
                    return null;
                }

                string trimmed = line.Trim();
                if (trimmed.StartsWith('#'))
                {
                    return trimmed.TrimStart('#').Trim();
                }
            }
        }
        catch (IOException)
        {
        }

        return null;
    }

    private static bool IsWritableDurablePath(string normalizedPath) =>
        string.Equals(normalizedPath, ContextSpaceLayout.STATE_FILE_NAME, StringComparison.OrdinalIgnoreCase)
        || normalizedPath.StartsWith(ContextSpaceLayout.PLANS_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase)
        || normalizedPath.StartsWith(ContextSpaceLayout.NOTES_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase);

    private static string EnsureEvidencePrefix(string relativePath)
    {
        string normalized = RelativePathNormalizer.NormalizeRelativePath(relativePath);
        return normalized.StartsWith(ContextSpaceLayout.EVIDENCE_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{ContextSpaceLayout.EVIDENCE_DIR_NAME}/{normalized}";
    }

    private static long CalculateDirectoryBytes(string directoryPath, string excludeFullPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0;
        }

        string fullExclude = Path.GetFullPath(excludeFullPath);
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFullPath(file), fullExclude, RelativePathNormalizer.PathComparison))
            {
                continue;
            }

            total += new FileInfo(file).Length;
        }

        return total;
    }

    private static bool ContainsNullByte(ReadOnlySpan<byte> data)
    {
        int checkLen = Math.Min(data.Length, 4096);
        return data[..checkLen].IndexOf((byte)0) >= 0;
    }

    private static string NormalizeLfWithTrailingNewline(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.EndsWith('\n') ? normalized : normalized + "\n";
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int count = 0;
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>
/// MCP 工具执行的统一结构化返回对象。
/// </summary>
public sealed class McpToolResult
{
    /// <summary>
    /// 指示工具执行是否发生业务拦截或错误。
    /// </summary>
    public bool IsError { get; set; }

    /// <summary>
    /// 返回给 AI Agent 的结构化负载对象。
    /// </summary>
    public object Payload { get; set; } = new { };

    /// <summary>
    /// 构造成功返回。
    /// </summary>
    /// <param name="payload">结果对象。</param>
    /// <returns>成功结果。</returns>
    public static McpToolResult Ok(object payload) => new()
    {
        IsError = false,
        Payload = payload,
    };

    /// <summary>
    /// 构造带中文错误说明的拦截返回。
    /// </summary>
    /// <param name="message">错误信息。</param>
    /// <returns>错误结果。</returns>
    public static McpToolResult Fail(string message) => new()
    {
        IsError = true,
        Payload = new { error = message },
    };

    /// <summary>
    /// 构造带结构化详情的拦截返回。
    /// </summary>
    /// <param name="payload">错误详情对象。</param>
    /// <returns>错误结果。</returns>
    public static McpToolResult Fail(object payload) => new()
    {
        IsError = true,
        Payload = payload,
    };
}

/// <summary>
/// 目录索引中的单个上下文文件摘要条目。
/// </summary>
public sealed class ContextFileIndexItem
{
    /// <summary>
    /// 相对工程上下文根目录的路径。
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// 文件大小（字节）。
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// 最后修改 UTC 时间。
    /// </summary>
    public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>
    /// Markdown 首行标题（非 Markdown 文件或无标题时为 <c>null</c>）。
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// 若为活跃证据，所属阶段 ID。
    /// </summary>
    public string? PhaseId { get; set; }

    /// <summary>
    /// 若为活跃证据，用途说明。
    /// </summary>
    public string? Purpose { get; set; }
}
