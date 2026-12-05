using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;

namespace Inver.Core.Import;

/// <summary>
/// 通用外部文档目录预分类与零 Token 安全导入引擎：不依赖任何特定目录名，强制拦截疑似明文凭据并按体量与语义安全落盘。
/// </summary>
public static class ExternalContextImporter
{
    private const int BINARY_SNIFF_BYTES = 512;

    private static readonly FrozenSet<string> IgnoredDirNames = new[]
    {
        ".git",
        ".hg",
        ".svn",
        "__pycache__",
        "node_modules",
        ".venv",
        "venv",
        "uv-cache",
        ".pytest_cache",
        ".mypy_cache",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> IgnoredFileNames = new[]
    {
        ".DS_Store",
        "Thumbs.db",
        "desktop.ini",
        ".gitkeep",
        ".gitignore",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> StateEntryFileNames = new[]
    {
        "STATE.md",
        "PROGRESS.md",
        "CURRENT_STATE.md",
        "STATUS.md",
        "INDEX.md",
        "README.md",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SecretExtensions = new[]
    {
        ".pem",
        ".key",
        ".pfx",
        ".p12",
        ".jks",
        ".kdbx",
        ".ppk",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ImageExtensions = new[]
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".gif",
        ".bmp",
        ".ico",
        ".svg",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ScratchDirKeywords = new[]
    {
        "tmp",
        "temp",
        "scratch",
        "cache",
        "caches",
        "dist",
        "build",
        "out",
        "bin",
        "obj",
        "artifacts",
        "dumps",
        "playwright-results",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ScratchDirPrefixes =
    [
        "publish-",
        "chromium",
        "ffmpeg-",
        "winldd-",
    ];

    private static readonly string[] ScratchDirSuffixes =
    [
        "-smoke",
        "-preview",
        "-build-output",
    ];

    private static readonly FrozenSet<string> ScratchBinaryExtensions = new[]
    {
        ".exe",
        ".dll",
        ".pdb",
        ".so",
        ".dylib",
        ".winmd",
        ".node",
        ".zip",
        ".7z",
        ".rar",
        ".tar",
        ".gz",
        ".tgz",
        ".xz",
        ".br",
        ".iso",
        ".bin",
        ".dmp",
        ".pak",
        ".hyb",
        ".cache",
        ".pyc",
        ".pyo",
        ".trx",
        ".map",
        ".sqlite",
        ".db",
        ".mp4",
        ".mov",
        ".avi",
        ".mkv",
        ".pcap",
        ".pcapng",
        ".nupkg",
        ".snupkg",
        ".whl",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ArchiveDirKeywords = new[]
    {
        "archive",
        "archives",
        "archived",
        "old",
        "history",
        "legacy",
        "done",
        "deprecated",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> PlanKeywords = new[]
    {
        "plan",
        "plans",
        "roadmap",
        "milestone",
        "milestones",
        "todo",
        "task",
        "tasks",
        "backlog",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> EvidenceDirKeywords = new[]
    {
        "evidence",
        "verify",
        "verification",
        "screenshot",
        "screenshots",
        "capture",
        "captures",
        "report",
        "reports",
        "logs",
        "log",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> TextDocumentExtensions = new[]
    {
        ".md",
        ".markdown",
        ".txt",
        ".rst",
        ".adoc",
        ".json",
        ".yaml",
        ".yml",
        ".toml",
        ".ini",
        ".cfg",
        ".csv",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> EvidenceArtifactExtensions = new[]
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".gif",
        ".svg",
        ".log",
        ".har",
        ".xml",
        ".html",
        ".ps1",
        ".sh",
        ".py",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 只读扫描任意外部目录并生成预分类计划（含疑似明文凭据检测、已批准泄漏豁免过滤、本地跳过机密识别与大文件降级标记）。
    /// </summary>
    /// <param name="sourceDirectory">待导入的外部目录路径。</param>
    /// <param name="limits">可选体积与行数护栏配置。</param>
    /// <param name="leakScanner">可选明文凭据防泄漏扫描器。</param>
    /// <param name="localization">可选语言服务。</param>
    /// <param name="exemptions">可选的当前工程已批准泄漏豁免列表。</param>
    /// <param name="localOnlySkippedSourcePaths">可选的本机已标记永久跳过的源绝对路径集合。</param>
    /// <param name="knownSecretValues">可选的当前工程已知明文凭据值列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完整的预分类计划。</returns>
    public static async Task<ImportPlan> PreviewAsync(
        string sourceDirectory,
        InverLimits? limits = null,
        ISecretLeakScanner? leakScanner = null,
        ILocalizationService? localization = null,
        IReadOnlyList<LeakExemptionEntry>? exemptions = null,
        IReadOnlySet<string>? localOnlySkippedSourcePaths = null,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"待导入的外部目录不存在: {sourceDirectory}");
        }

        string fullSourceRoot = Path.GetFullPath(sourceDirectory);
        InverLimits effectiveLimits = limits ?? new InverLimits();
        ILocalizationService loc = localization ?? LocalizationService.Default;

        ImportPlan plan = new()
        {
            SourceDirectory = fullSourceRoot,
        };

        List<string> filePaths = CollectSourceFiles(fullSourceRoot, cancellationToken);
        foreach (string fullPath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relPath = RelativePathNormalizer.ToRelativePath(fullSourceRoot, fullPath);
            long sizeBytes = new FileInfo(fullPath).Length;
            plan.TotalBytes += sizeBytes;

            ImportFileItem item = await ClassifyFileAsync(
                fullPath,
                relPath,
                sizeBytes,
                effectiveLimits,
                leakScanner,
                loc,
                exemptions,
                localOnlySkippedSourcePaths,
                knownSecretValues,
                cancellationToken);
            plan.Items.Add(item);
        }

        return plan;
    }

    /// <summary>
    /// 按预分类计划执行零 Token 安全快速导入：只读复制源文件，硬跳过所有疑似凭据文件，并将大文件或无阶段证据隔离在本地 <c>scratch/</c>。
    /// </summary>
    /// <param name="plan">预分类导入计划。</param>
    /// <param name="worktreePath">目标工程上下文工作树根目录。</param>
    /// <param name="limits">可选护栏阈值。</param>
    /// <param name="options">可选执行选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导入执行结果报告。</returns>
    public static async Task<ImportExecutionResult> ExecuteFastImportAsync(
        ImportPlan plan,
        string worktreePath,
        InverLimits? limits = null,
        ImportExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
        {
            throw new DirectoryNotFoundException($"目标工程上下文工作树不存在: {worktreePath}");
        }

        InverLimits effectiveLimits = limits ?? new InverLimits();
        ImportExecutionOptions effectiveOptions = options ?? new ImportExecutionOptions();
        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        bool hasValidActivePhase = manifest is not null
            && !string.IsNullOrWhiteSpace(effectiveOptions.ActivePhaseId)
            && manifest.Phases.Any(p =>
                string.Equals(p.Id, effectiveOptions.ActivePhaseId, StringComparison.OrdinalIgnoreCase)
                && p.Status == PhaseStatus.Active);

        long currentEvidenceBytes = ComputeDirectoryBytes(Path.Combine(worktreePath, ContextSpaceLayout.EVIDENCE_DIR_NAME));
        ImportExecutionResult result = new();
        List<string> entryNotePaths = [];
        bool replacedRootStateFile = false;
        bool manifestDirty = false;

        foreach (ImportFileItem item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ImportCategory effectiveCategory = item.Category;
            string? effectiveTarget = item.PlannedTargetRelativePath;

            if (item.Category == ImportCategory.SecretCandidate)
            {
                switch (item.SecretDisposition)
                {
                    case ImportSecretDisposition.MarkLocalOnlySkip:
                        result.SkippedLocalOnlyFiles.Add(item);
                        continue;

                    case ImportSecretDisposition.ConvertToSealedSecret:
                        result.PendingSealedSecretConversions.Add(item);
                        continue;

                    case ImportSecretDisposition.AllowWithExemption:
                        effectiveCategory = item.FallbackCategory ?? ImportCategory.Note;
                        effectiveTarget = item.FallbackTargetRelativePath
                            ?? BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, item.SourceRelativePath);
                        result.ApprovedExemptedItems.Add(item);
                        break;

                    default:
                        result.SkippedSecretCandidates.Add(item);
                        continue;
                }
            }

            if (effectiveCategory == ImportCategory.Scratch)
            {
                string scratchRel = BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, item.SourceRelativePath);
                CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, scratchRel));
                result.ImportedScratchFiles.Add(scratchRel);
                continue;
            }

            if (effectiveCategory == ImportCategory.Evidence)
            {
                bool canStoreAsActiveEvidence = hasValidActivePhase
                    && item.SizeBytes <= effectiveLimits.MaxEvidenceFileBytes
                    && currentEvidenceBytes + item.SizeBytes <= effectiveLimits.MaxEvidenceTotalBytes;

                if (canStoreAsActiveEvidence && manifest is not null)
                {
                    string evidenceRel = BuildTargetPath(ContextSpaceLayout.EVIDENCE_DIR_NAME, item.SourceRelativePath);
                    CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, evidenceRel));
                    currentEvidenceBytes += item.SizeBytes;
                    manifest.Evidence.RemoveAll(e => string.Equals(e.Path, evidenceRel, StringComparison.OrdinalIgnoreCase));
                    manifest.Evidence.Add(new EvidenceEntry
                    {
                        Path = evidenceRel,
                        PhaseId = effectiveOptions.ActivePhaseId!, // SAFE: hasValidActivePhase 为 true 时 ActivePhaseId 非空。
                        Purpose = $"Imported from {item.SourceRelativePath}",
                        AddedAtUtc = DateTimeOffset.UtcNow,
                    });
                    manifestDirty = true;
                    result.ImportedTrackedFiles.Add(evidenceRel);
                    continue;
                }

                string demotedRel = BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, item.SourceRelativePath);
                CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, demotedRel));
                result.ImportedScratchFiles.Add(demotedRel);
                result.DemotedEvidenceCount++;
                continue;
            }

            string targetRel = effectiveTarget
                ?? BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, item.SourceRelativePath);
            CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, targetRel));
            result.ImportedTrackedFiles.Add(targetRel);

            if (effectiveCategory == ImportCategory.StateEntry)
            {
                if (string.Equals(targetRel, ContextSpaceLayout.STATE_FILE_NAME, StringComparison.OrdinalIgnoreCase))
                {
                    replacedRootStateFile = true;
                }
                else
                {
                    entryNotePaths.Add(targetRel);
                }
            }
        }

        if (manifestDirty && manifest is not null)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        // 若源目录本身未提供根 STATE.md，但包含 PROGRESS.md / README.md 等入口文档，则以无痕方式将入口链接补录至根 STATE.md。
        if (effectiveOptions.UpdateStateEntry && !replacedRootStateFile && entryNotePaths.Count > 0)
        {
            await AppendEntryLinksToStateAsync(
                worktreePath,
                entryNotePaths,
                cancellationToken);
        }

        return result;
    }

    private static List<string> CollectSourceFiles(string rootDir, CancellationToken cancellationToken)
    {
        List<string> results = [];
        Stack<string> pending = new();
        pending.Push(rootDir);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = pending.Pop();

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (string subDir in subDirs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(subDir);
                if (IgnoredDirNames.Contains(name))
                {
                    continue;
                }

                try
                {
                    FileAttributes attrs = File.GetAttributes(subDir);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    continue;
                }

                pending.Push(subDir);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (string file in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(file);
                if (IgnoredFileNames.Contains(fileName))
                {
                    continue;
                }

                results.Add(file);
            }
        }

        return results;
    }

    private static async Task<ImportFileItem> ClassifyFileAsync(
        string fullPath,
        string relPath,
        long sizeBytes,
        InverLimits limits,
        ISecretLeakScanner? leakScanner,
        ILocalizationService loc,
        IReadOnlyList<LeakExemptionEntry>? exemptions,
        IReadOnlySet<string>? localOnlySkippedSourcePaths,
        IReadOnlyList<string>? knownSecretValues,
        CancellationToken cancellationToken)
    {
        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);
        string[] segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isRootFile = segments.Length == 1;

        // 0. 已由开发者在本机标记为“本地跳过机密”的源文件直接静默跳过，不再重复弹窗拦截。
        string normalizedFullPath = Path.GetFullPath(fullPath);
        if (localOnlySkippedSourcePaths is not null && localOnlySkippedSourcePaths.Contains(normalizedFullPath))
        {
            ImportFileItem skippedItem = CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.SecretCandidate,
                null,
                loc.GetString("import.reason.local_only_skip"));
            skippedItem.IsPreSkippedLocalOnly = true;
            skippedItem.SecretDisposition = ImportSecretDisposition.MarkLocalOnlySkip;
            return skippedItem;
        }

        // 先计算常规非凭据落点，以便开发者批准豁免放行时能落盘到正确目录，并用于比对已有路径级豁免。
        bool isLikelyBinary = ImageExtensions.Contains(ext) || IsLikelyBinaryFile(fullPath);
        (ImportCategory fallbackCategory, string fallbackTarget, string fallbackReason) = ClassifyRegularBucket(
            relPath,
            fileName,
            ext,
            segments,
            isRootFile,
            sizeBytes,
            isLikelyBinary,
            limits,
            loc);

        // 1. 高确定性硬密钥扩展名与 .env 系列无论位于何种目录均优先拦截（若目标路径已被整文件豁免则放行）。
        if (IsHardSecretFile(fileName, ext))
        {
            bool fileExempted = IsWholeFileExempted(fallbackTarget, relPath, exemptions);
            if (!fileExempted)
            {
                ImportFileItem hardSecretItem = CreateItem(
                    relPath,
                    fullPath,
                    sizeBytes,
                    ImportCategory.SecretCandidate,
                    null,
                    loc.GetString("import.reason.secret_filename"));
                hardSecretItem.IsHardSecretFilename = true;
                hardSecretItem.FallbackCategory = fallbackCategory == ImportCategory.Scratch ? ImportCategory.Note : fallbackCategory;
                hardSecretItem.FallbackTargetRelativePath = fallbackCategory == ImportCategory.Scratch
                    ? BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath)
                    : fallbackTarget;
                return hardSecretItem;
            }
        }

        // 2. 临时/构建输出目录及二进制构建产物直接归入纯本地 scratch/，避免将依赖库 DLL 或构建 JSON 误判为凭据或笔记。
        if (HasScratchDirectorySegment(segments) || ScratchBinaryExtensions.Contains(ext))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Scratch,
                BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
                loc.GetString("import.reason.temp_or_binary"));
        }

        // 3. 普通文本文件不再仅凭文件名含 token/secret/key 一刀切拦截，统一交由内容防泄漏扫描器把关。
        if (!isLikelyBinary && leakScanner is not null && sizeBytes <= limits.MaxEvidenceFileBytes)
        {
            IReadOnlyList<SecretLeakFinding> rawLeaks = await leakScanner.ScanFileAsync(
                fullPath,
                fallbackTarget,
                knownSecretValues,
                cancellationToken);
            IReadOnlyList<SecretLeakFinding> activeLeaks = LeakExemptionMatcher.FilterFindings(rawLeaks, exemptions);
            if (activeLeaks.Count > 0)
            {
                ImportFileItem contentSecretItem = CreateItem(
                    relPath,
                    fullPath,
                    sizeBytes,
                    ImportCategory.SecretCandidate,
                    null,
                    loc.Format("import.reason.secret_content", activeLeaks.Count));
                contentSecretItem.LeakFindings.AddRange(activeLeaks);
                contentSecretItem.FallbackCategory = fallbackCategory;
                contentSecretItem.FallbackTargetRelativePath = fallbackTarget;
                return contentSecretItem;
            }
        }

        return CreateItem(
            relPath,
            fullPath,
            sizeBytes,
            fallbackCategory,
            fallbackTarget,
            fallbackReason);
    }

    private static (ImportCategory Category, string TargetRelPath, string Reason) ClassifyRegularBucket(
        string relPath,
        string fileName,
        string ext,
        string[] segments,
        bool isRootFile,
        long sizeBytes,
        bool isLikelyBinary,
        InverLimits limits,
        ILocalizationService loc)
    {
        if (HasScratchDirectorySegment(segments) || ScratchBinaryExtensions.Contains(ext))
        {
            return (
                ImportCategory.Scratch,
                BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
                loc.GetString("import.reason.temp_or_binary"));
        }

        if (sizeBytes > limits.MaxEvidenceFileBytes)
        {
            return (
                ImportCategory.Scratch,
                BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
                loc.GetString("import.reason.oversized"));
        }

        if (!isLikelyBinary && HasMatchingDirectorySegment(segments, ArchiveDirKeywords))
        {
            return (
                ImportCategory.Archive,
                BuildTargetPath(ContextSpaceLayout.ARCHIVE_DIR_NAME, relPath),
                loc.GetString("import.reason.archive"));
        }

        if (!isLikelyBinary && isRootFile && StateEntryFileNames.Contains(fileName))
        {
            // 源根目录自带 STATE.md 时直接成为目标工程最新的根 STATE.md，其他入口文档归入 notes/ 根目录。
            string stateTarget = string.Equals(fileName, ContextSpaceLayout.STATE_FILE_NAME, StringComparison.OrdinalIgnoreCase)
                ? ContextSpaceLayout.STATE_FILE_NAME
                : BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath);
            return (
                ImportCategory.StateEntry,
                stateTarget,
                loc.GetString("import.reason.state_entry"));
        }

        // 源目录已显式归置于顶层 notes/ 下的纯文本文档直接保留在 notes/，避免因文件名含 plan/task 词元被移错桶。
        if (!isLikelyBinary
            && segments.Length >= 2
            && string.Equals(segments[0], ContextSpaceLayout.NOTES_DIR_NAME, StringComparison.OrdinalIgnoreCase))
        {
            return (
                ImportCategory.Note,
                BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath),
                loc.GetString("import.reason.note"));
        }

        if (!isLikelyBinary && (HasMatchingDirectorySegment(segments, PlanKeywords) || FileNameMatchesKeyword(fileName, PlanKeywords)))
        {
            return (
                ImportCategory.Plan,
                BuildTargetPath(ContextSpaceLayout.PLANS_DIR_NAME, relPath),
                loc.GetString("import.reason.plan"));
        }

        if (HasMatchingDirectorySegment(segments, EvidenceDirKeywords) || EvidenceArtifactExtensions.Contains(ext))
        {
            return (
                ImportCategory.Evidence,
                BuildTargetPath(ContextSpaceLayout.EVIDENCE_DIR_NAME, relPath),
                loc.GetString("import.reason.evidence"));
        }

        if (!isLikelyBinary || TextDocumentExtensions.Contains(ext))
        {
            return (
                ImportCategory.Note,
                BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath),
                loc.GetString("import.reason.note"));
        }

        return (
            ImportCategory.Scratch,
            BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
            loc.GetString("import.reason.temp_or_binary"));
    }

    private static bool IsWholeFileExempted(
        string targetRelPath,
        string sourceRelPath,
        IReadOnlyList<LeakExemptionEntry>? exemptions)
    {
        if (exemptions is null || exemptions.Count == 0)
        {
            return false;
        }

        return exemptions.Any(entry =>
            entry.Scope == LeakExemptionScope.WholeFile
            && (string.Equals(entry.RelativePath, targetRelPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.RelativePath, sourceRelPath, StringComparison.OrdinalIgnoreCase)));
    }

    private static ImportFileItem CreateItem(
        string relPath,
        string fullPath,
        long sizeBytes,
        ImportCategory category,
        string? targetRelPath,
        string reason) => new()
    {
        SourceRelativePath = relPath,
        SourceFullPath = fullPath,
        SizeBytes = sizeBytes,
        Category = category,
        PlannedTargetRelativePath = targetRelPath,
        Reason = reason,
    };

    private static string BuildTargetPath(string topDir, string sourceRelPath)
    {
        string normalized = sourceRelPath.Replace('\\', '/').TrimStart('/');
        string redundantPrefix = $"{topDir}/";
        // 若源路径已位于同名顶层语义目录（如 plans/...、notes/...、archive/...、evidence/...、scratch/...）下，
        // 剥离重复前缀使其直接成为标准一级目录内容，绝不生成 imported/ 或 plans/plans/ 这类嵌套目录。
        if (normalized.StartsWith(redundantPrefix, StringComparison.OrdinalIgnoreCase)
            && normalized.Length > redundantPrefix.Length)
        {
            normalized = normalized[redundantPrefix.Length..];
        }

        return $"{topDir}/{normalized}";
    }

    private static bool IsHardSecretFile(string fileName, string extension) =>
        fileName.Equals(".env", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
        || SecretExtensions.Contains(extension);

    private static bool HasScratchDirectorySegment(string[] segments)
    {
        for (int index = 0; index < segments.Length - 1; index++)
        {
            string segment = segments[index];
            if (ScratchDirKeywords.Contains(segment))
            {
                return true;
            }

            foreach (string prefix in ScratchDirPrefixes)
            {
                if (segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            foreach (string suffix in ScratchDirSuffixes)
            {
                if (segment.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasMatchingDirectorySegment(string[] segments, FrozenSet<string> keywords)
    {
        for (int index = 0; index < segments.Length - 1; index++)
        {
            if (keywords.Contains(segments[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FileNameMatchesKeyword(string fileName, FrozenSet<string> keywords)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string[] tokens = stem.Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            if (keywords.Contains(token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLikelyBinaryFile(string filePath)
    {
        try
        {
            using FileStream stream = File.OpenRead(filePath);
            Span<byte> buffer = stackalloc byte[BINARY_SNIFF_BYTES];
            int read = stream.Read(buffer);
            return buffer[..read].IndexOf((byte)0) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void CopyFileSafely(string sourcePath, string destPath)
    {
        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.Copy(sourcePath, destPath, overwrite: true);
    }

    private static long ComputeDirectoryBytes(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0L;
        }

        long total = 0L;
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

    private static async Task AppendEntryLinksToStateAsync(
        string worktreePath,
        List<string> entryNotePaths,
        CancellationToken cancellationToken)
    {
        string statePath = Path.Combine(worktreePath, ContextSpaceLayout.STATE_FILE_NAME);
        string existing = File.Exists(statePath)
            ? await File.ReadAllTextAsync(statePath, InverFileStore.Utf8NoBom, cancellationToken)
            : string.Empty;

        List<string> missingLinks = [];
        foreach (string notePath in entryNotePaths)
        {
            string linkToken = $"`{notePath}`";
            if (!existing.Contains(linkToken, StringComparison.OrdinalIgnoreCase))
            {
                missingLinks.Add(notePath);
            }
        }

        if (missingLinks.Count == 0)
        {
            return;
        }

        StringBuilder sb = new(existing.TrimEnd());
        if (sb.Length > 0)
        {
            sb.Append("\n\n");
        }

        if (!existing.Contains("## Entry Documents", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("## Entry Documents\n\n");
        }

        foreach (string notePath in missingLinks)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- `{notePath}`\n");
        }

        await File.WriteAllTextAsync(statePath, sb.ToString(), InverFileStore.Utf8NoBom, cancellationToken);
    }
}
