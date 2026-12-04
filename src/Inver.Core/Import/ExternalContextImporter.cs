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
    private const string IMPORTED_SUBDIR = "imported";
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

    private static readonly FrozenSet<string> SecretDirNames = new[]
    {
        "secret",
        "secrets",
        "credential",
        "credentials",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SecretNameTokens = new[]
    {
        "secret",
        "secrets",
        "credential",
        "credentials",
        "password",
        "passwd",
        "apikey",
        "token",
        "tokens",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SecretNamePhrases = new[]
    {
        "api key",
        "private key",
        "secret key",
        "access token",
        "refresh token",
        "auth token",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> MarkdownDocExtensions = new[]
    {
        ".md",
        ".markdown",
        ".rst",
        ".adoc",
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
    /// 只读扫描任意外部目录并生成预分类计划（含疑似明文凭据检测与大文件降级标记）。
    /// </summary>
    /// <param name="sourceDirectory">待导入的外部目录路径。</param>
    /// <param name="limits">可选体积与行数护栏配置。</param>
    /// <param name="leakScanner">可选明文凭据防泄漏扫描器。</param>
    /// <param name="localization">可选语言服务。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完整的预分类计划。</returns>
    public static async Task<ImportPlan> PreviewAsync(
        string sourceDirectory,
        InverLimits? limits = null,
        ISecretLeakScanner? leakScanner = null,
        ILocalizationService? localization = null,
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
        List<string> importedStateNotePaths = [];
        bool manifestDirty = false;

        foreach (ImportFileItem item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (item.Category == ImportCategory.SecretCandidate)
            {
                result.SkippedSecretCandidates.Add(item);
                continue;
            }

            if (item.Category == ImportCategory.Scratch)
            {
                string scratchRel = BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, item.SourceRelativePath);
                CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, scratchRel));
                result.ImportedScratchFiles.Add(scratchRel);
                continue;
            }

            if (item.Category == ImportCategory.Evidence)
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

            string targetRel = item.PlannedTargetRelativePath
                ?? BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, item.SourceRelativePath);
            CopyFileSafely(item.SourceFullPath, ContextSpaceLayout.ResolveSafePath(worktreePath, targetRel));
            result.ImportedTrackedFiles.Add(targetRel);

            if (item.Category == ImportCategory.StateEntry)
            {
                importedStateNotePaths.Add(targetRel);
            }
        }

        if (manifestDirty && manifest is not null)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        if (effectiveOptions.UpdateStateEntry && importedStateNotePaths.Count > 0)
        {
            await AppendImportedEntrySummaryToStateAsync(
                worktreePath,
                plan,
                importedStateNotePaths,
                result,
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
        CancellationToken cancellationToken)
    {
        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);
        string[] segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isRootFile = segments.Length == 1;

        // 1. 硬密钥扩展名与 .env 系列无论位于何种目录均优先拦截，避免明文凭据外泄。
        if (IsHardSecretFile(fileName, ext))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.SecretCandidate,
                null,
                loc.GetString("import.reason.secret_filename"));
        }

        // 2. 临时/构建输出目录及二进制构建产物直接归入纯本地 scratch/，避免将依赖库 DLL 或构建 JSON 误判为机密或笔记。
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

        // 3. 针对非二进制且非图片的文本文件执行凭据目录/词元边界文件名拦截与内容防泄漏扫描。
        bool isLikelyBinary = ImageExtensions.Contains(ext) || IsLikelyBinaryFile(fullPath);
        if (!isLikelyBinary && IsSecretTextPath(segments, fileName, ext))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.SecretCandidate,
                null,
                loc.GetString("import.reason.secret_filename"));
        }

        if (!isLikelyBinary && leakScanner is not null && sizeBytes <= limits.MaxEvidenceFileBytes)
        {
            IReadOnlyList<SecretLeakFinding> leaks = await leakScanner.ScanFileAsync(
                fullPath,
                relPath,
                cancellationToken: cancellationToken);
            if (leaks.Count > 0)
            {
                return CreateItem(
                    relPath,
                    fullPath,
                    sizeBytes,
                    ImportCategory.SecretCandidate,
                    null,
                    loc.Format("import.reason.secret_content", leaks.Count));
            }
        }

        // 4. 超过单文件体积上限的文件保守落盘至本地 scratch/。
        if (sizeBytes > limits.MaxEvidenceFileBytes)
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Scratch,
                BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
                loc.GetString("import.reason.oversized"));
        }

        // 3. 已归档目录文档归入 archive/。
        if (!isLikelyBinary && HasMatchingDirectorySegment(segments, ArchiveDirKeywords))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Archive,
                BuildTargetPath(ContextSpaceLayout.ARCHIVE_DIR_NAME, relPath),
                loc.GetString("import.reason.archive"));
        }

        // 4. 根级状态/进度/索引入口文档先归入 notes/imported/ 并标记为入口候选。
        if (!isLikelyBinary && isRootFile && StateEntryFileNames.Contains(fileName))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.StateEntry,
                BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath),
                loc.GetString("import.reason.state_entry"));
        }

        // 5. 计划/路线图/任务文档归入 plans/。
        if (!isLikelyBinary && (HasMatchingDirectorySegment(segments, PlanKeywords) || FileNameMatchesKeyword(fileName, PlanKeywords)))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Plan,
                BuildTargetPath(ContextSpaceLayout.PLANS_DIR_NAME, relPath),
                loc.GetString("import.reason.plan"));
        }

        // 6. 验证产物/截图/脚本在体积范围内归入 Evidence 候选。
        if (HasMatchingDirectorySegment(segments, EvidenceDirKeywords) || EvidenceArtifactExtensions.Contains(ext))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Evidence,
                BuildTargetPath(ContextSpaceLayout.EVIDENCE_DIR_NAME, relPath),
                loc.GetString("import.reason.evidence"));
        }

        // 7. 其余文本文档归入 notes/；未知二进制文件保守落入本地 scratch/。
        if (!isLikelyBinary || TextDocumentExtensions.Contains(ext))
        {
            return CreateItem(
                relPath,
                fullPath,
                sizeBytes,
                ImportCategory.Note,
                BuildTargetPath(ContextSpaceLayout.NOTES_DIR_NAME, relPath),
                loc.GetString("import.reason.note"));
        }

        return CreateItem(
            relPath,
            fullPath,
            sizeBytes,
            ImportCategory.Scratch,
            BuildTargetPath(ContextSpaceLayout.SCRATCH_DIR_NAME, relPath),
            loc.GetString("import.reason.temp_or_binary"));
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

    private static string BuildTargetPath(string topDir, string sourceRelPath) =>
        $"{topDir}/{IMPORTED_SUBDIR}/{sourceRelPath}";

    private static bool IsHardSecretFile(string fileName, string extension) =>
        fileName.Equals(".env", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
        || SecretExtensions.Contains(extension);

    private static bool IsSecretTextPath(string[] segments, string fileName, string extension)
    {
        if (HasMatchingDirectorySegment(segments, SecretDirNames))
        {
            return true;
        }

        // Markdown/文档型文件可能仅讨论 token/secret 设计方案，交由内容扫描器把关，不按标题词一刀切拦截。
        if (MarkdownDocExtensions.Contains(extension))
        {
            return false;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string[] tokens = stem.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        foreach (string token in tokens)
        {
            if (SecretNameTokens.Contains(token))
            {
                return true;
            }
        }

        if (tokens.Length >= 2 && string.Equals(tokens[^1], "key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string normalizedPhrase = string.Join(' ', tokens);
        foreach (string phrase in SecretNamePhrases)
        {
            if (normalizedPhrase.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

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

    private static async Task AppendImportedEntrySummaryToStateAsync(
        string worktreePath,
        ImportPlan plan,
        List<string> importedStateNotePaths,
        ImportExecutionResult result,
        CancellationToken cancellationToken)
    {
        string statePath = Path.Combine(worktreePath, ContextSpaceLayout.STATE_FILE_NAME);
        string existing = File.Exists(statePath)
            ? await File.ReadAllTextAsync(statePath, InverFileStore.Utf8NoBom, cancellationToken)
            : string.Empty;

        StringBuilder sb = new(existing.TrimEnd());
        if (sb.Length > 0)
        {
            sb.Append("\n\n");
        }

        sb.Append("## Imported Context Index\n\n");
        sb.Append(
            CultureInfo.InvariantCulture,
            $"- Source: `{Path.GetFileName(plan.SourceDirectory)}` ({result.ImportedTrackedFiles.Count} tracked, {result.ImportedScratchFiles.Count} scratch, {result.SkippedSecretCandidates.Count} secret candidates skipped)\n");
        foreach (string notePath in importedStateNotePaths)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- Entry doc: `{notePath}`\n");
        }

        await File.WriteAllTextAsync(statePath, sb.ToString(), InverFileStore.Utf8NoBom, cancellationToken);
    }
}
