namespace Inver.Core.Paths;

/// <summary>
/// 执行受管工程本机目录迁移的文件系统引擎：同卷优先走操作系统级原子重命名，跨卷或可中断逐文件迁移在失败或取消时执行冲突可控回滚。
/// </summary>
public static class ProjectDirectoryMover
{
    private const int WIN32_ERROR_NOT_SAME_DEVICE = unchecked((int)0x80070011);
    private const int UNIX_EXDEV = 18;

    /// <summary>
    /// 将本机受管工程目录从源路径安全迁移至目标路径；绝不覆盖已有目标，也绝不删除原路径遗留的空父目录。
    /// </summary>
    /// <param name="sourceDir">源工程绝对路径。</param>
    /// <param name="targetDir">目标工程绝对路径。</param>
    /// <param name="options">可选的迁移与回滚冲突处理选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化迁移与回滚结果。</returns>
    public static async Task<DirectoryMoveResult> MoveAsync(
        string sourceDir,
        string targetDir,
        DirectoryMoveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDir))
        {
            throw new ArgumentException("源目录路径不能为空。", nameof(sourceDir));
        }

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new ArgumentException("目标目录路径不能为空。", nameof(targetDir));
        }

        DirectoryMoveOptions effectiveOptions = options ?? new DirectoryMoveOptions();
        string fullSource = RelativePathNormalizer.NormalizeRootPath(sourceDir);
        string fullTarget = RelativePathNormalizer.NormalizeRootPath(targetDir);

        if (!Directory.Exists(fullSource))
        {
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = $"源目录不存在: {fullSource}",
            };
        }

        if (string.Equals(fullSource, fullTarget, RelativePathNormalizer.PathComparison))
        {
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = "目标路径与当前路径相同，无需移动。",
            };
        }

        if (IsAncestorOrDescendant(fullSource, fullTarget))
        {
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = "不允许将工程目录移动到自身子目录或父目录位置。",
            };
        }

        if (Directory.Exists(fullTarget) || File.Exists(fullTarget))
        {
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = $"目标路径已存在文件或目录，已阻断移动以避免覆盖: {fullTarget}",
            };
        }

        cancellationToken.ThrowIfCancellationRequested();

        List<string> createdParentDirs = EnsureTargetParentDirectories(fullTarget);

        if (!effectiveOptions.ForceFileByFile)
        {
            try
            {
                Directory.Move(fullSource, fullTarget);
                return new DirectoryMoveResult
                {
                    Succeeded = true,
                    UsedAtomicMove = true,
                };
            }
            catch (IOException ex) when (IsCrossVolumeMoveError(ex, fullSource, fullTarget))
            {
                // 跨卷或跨挂载点不支持原子重命名，优雅降级至逐文件迁移并启用中断回滚保护。
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CleanupEmptyDirectories(createdParentDirs);
                return new DirectoryMoveResult
                {
                    Succeeded = false,
                    UsedAtomicMove = false,
                    ErrorMessage = ex.Message,
                };
            }
        }

        return await MoveFileByFileWithRollbackAsync(
            fullSource,
            fullTarget,
            createdParentDirs,
            effectiveOptions,
            cancellationToken);
    }

    private static async Task<DirectoryMoveResult> MoveFileByFileWithRollbackAsync(
        string fullSource,
        string fullTarget,
        List<string> createdParentDirs,
        DirectoryMoveOptions options,
        CancellationToken cancellationToken)
    {
        List<string> sourceSubDirs = [];
        List<string> sourceFiles = [];

        try
        {
            CollectTreeEntries(fullSource, sourceSubDirs, sourceFiles);
            Directory.CreateDirectory(fullTarget);
            foreach (string relSubDir in sourceSubDirs)
            {
                Directory.CreateDirectory(Path.Combine(fullTarget, relSubDir));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteEmptySubtree(fullTarget);
            CleanupEmptyDirectories(createdParentDirs);
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = ex.Message,
            };
        }

        List<MovedFileRecord> movedFiles = new(sourceFiles.Count);
        int totalFiles = sourceFiles.Count;

        try
        {
            foreach (string relFile in sourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string srcFile = Path.Combine(fullSource, relFile);
                string dstFile = Path.Combine(fullTarget, relFile);
                string? dstParent = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(dstParent))
                {
                    Directory.CreateDirectory(dstParent);
                }

                MoveSingleFileCrossVolumeSafe(srcFile, dstFile, overwrite: false);
                movedFiles.Add(new MovedFileRecord
                {
                    RelativePath = relFile.Replace('\\', '/'),
                    SourceFullPath = srcFile,
                    TargetFullPath = dstFile,
                });

                options.OnProgress?.Invoke(movedFiles.Count, totalFiles, relFile.Replace('\\', '/'));
            }

            // 全部文件迁移完成后，仅移除已清空的源工程目录树本身，绝不向上删除原有空父目录。
            TryDeleteEmptySubtree(fullSource);

            return new DirectoryMoveResult
            {
                Succeeded = true,
                UsedAtomicMove = false,
                MovedFileCount = movedFiles.Count,
            };
        }
        catch (OperationCanceledException)
        {
            RollbackSummary rollback = await RollbackMovedFilesAsync(
                movedFiles,
                fullTarget,
                createdParentDirs,
                options);
            return new DirectoryMoveResult
            {
                Succeeded = false,
                UsedAtomicMove = false,
                WasCancelled = true,
                RolledBack = true,
                MovedFileCount = movedFiles.Count,
                RestoredFileCount = rollback.RestoredCount,
                RollbackOverwrittenCount = rollback.OverwrittenCount,
                RollbackSkippedFiles = rollback.SkippedFiles,
                ErrorMessage = "工程迁移已取消并执行文件回滚恢复。",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RollbackSummary rollback = await RollbackMovedFilesAsync(
                movedFiles,
                fullTarget,
                createdParentDirs,
                options);
            return new DirectoryMoveResult
            {
                Succeeded = false,
                UsedAtomicMove = false,
                WasCancelled = false,
                RolledBack = true,
                MovedFileCount = movedFiles.Count,
                RestoredFileCount = rollback.RestoredCount,
                RollbackOverwrittenCount = rollback.OverwrittenCount,
                RollbackSkippedFiles = rollback.SkippedFiles,
                ErrorMessage = ex.Message,
            };
        }
    }

    private static async Task<RollbackSummary> RollbackMovedFilesAsync(
        List<MovedFileRecord> movedFiles,
        string fullTarget,
        List<string> createdParentDirs,
        DirectoryMoveOptions options)
    {
        RollbackSummary summary = new();
        RollbackConflictDecision? stickyDecision = null;

        for (int index = movedFiles.Count - 1; index >= 0; index--)
        {
            MovedFileRecord item = movedFiles[index];
            if (!File.Exists(item.TargetFullPath))
            {
                continue;
            }

            string? srcParent = Path.GetDirectoryName(item.SourceFullPath);
            if (!string.IsNullOrEmpty(srcParent))
            {
                Directory.CreateDirectory(srcParent);
            }

            bool sourceConflictExists = File.Exists(item.SourceFullPath);
            if (!sourceConflictExists)
            {
                MoveSingleFileCrossVolumeSafe(item.TargetFullPath, item.SourceFullPath, overwrite: false);
                summary.RestoredCount++;
                continue;
            }

            RollbackConflictDecision decision = stickyDecision
                ?? await ResolveConflictDecisionAsync(item, options);

            if (decision == RollbackConflictDecision.OverwriteAll)
            {
                stickyDecision = RollbackConflictDecision.OverwriteAll;
            }
            else if (decision == RollbackConflictDecision.SkipAll)
            {
                stickyDecision = RollbackConflictDecision.SkipAll;
            }

            bool shouldOverwrite = decision is RollbackConflictDecision.Overwrite or RollbackConflictDecision.OverwriteAll;
            if (shouldOverwrite)
            {
                MoveSingleFileCrossVolumeSafe(item.TargetFullPath, item.SourceFullPath, overwrite: true);
                summary.RestoredCount++;
                summary.OverwrittenCount++;
            }
            else
            {
                // 选择跳过时保留原路径新产生的文件，同时不删除目标位置的已迁移副本以免静默丢数据。
                summary.SkippedFiles.Add(item.RelativePath);
            }
        }

        TryDeleteEmptySubtree(fullTarget);
        CleanupEmptyDirectories(createdParentDirs);
        return summary;
    }

    private static async Task<RollbackConflictDecision> ResolveConflictDecisionAsync(
        MovedFileRecord item,
        DirectoryMoveOptions options)
    {
        if (options.ResolveRollbackConflictAsync is null)
        {
            return RollbackConflictDecision.Skip;
        }

        FileInfo sourceInfo = new(item.SourceFullPath);
        FileInfo targetInfo = new(item.TargetFullPath);
        RollbackConflictContext context = new()
        {
            RelativePath = item.RelativePath,
            SourceFilePath = item.SourceFullPath,
            TargetFilePath = item.TargetFullPath,
            ExistingSourceSizeBytes = sourceInfo.Exists ? sourceInfo.Length : 0,
            MovedFileSizeBytes = targetInfo.Exists ? targetInfo.Length : 0,
        };

        return await options.ResolveRollbackConflictAsync(context, CancellationToken.None);
    }

    private static void MoveSingleFileCrossVolumeSafe(string sourceFile, string targetFile, bool overwrite)
    {
        FileAttributes originalAttrs = File.GetAttributes(sourceFile);
        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourceFile);

        if (overwrite && File.Exists(targetFile))
        {
            ClearReadOnlyAttribute(targetFile);
        }

        File.Copy(sourceFile, targetFile, overwrite);

        try
        {
            File.SetLastWriteTimeUtc(targetFile, lastWriteUtc);
            File.SetAttributes(targetFile, originalAttrs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 元数据属性回写受文件系统限制时不阻断主文件迁移。
        }

        ClearReadOnlyAttribute(sourceFile);
        File.Delete(sourceFile);
    }

    private static void ClearReadOnlyAttribute(string filePath)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void CollectTreeEntries(
        string rootDir,
        List<string> relativeSubDirs,
        List<string> relativeFiles)
    {
        Stack<string> pending = new();
        pending.Push(rootDir);

        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string subDir in Directory.EnumerateDirectories(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                relativeSubDirs.Add(Path.GetRelativePath(rootDir, subDir));
                pending.Push(subDir);
            }

            foreach (string file in Directory.EnumerateFiles(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                relativeFiles.Add(Path.GetRelativePath(rootDir, file));
            }
        }
    }

    private static List<string> EnsureTargetParentDirectories(string fullTarget)
    {
        string? parent = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrEmpty(parent))
        {
            return [];
        }

        List<string> missingAncestors = [];
        string? cursor = parent;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
        {
            missingAncestors.Add(cursor);
            string? next = Path.GetDirectoryName(cursor);
            if (string.Equals(next, cursor, RelativePathNormalizer.PathComparison))
            {
                break;
            }

            cursor = next;
        }

        Directory.CreateDirectory(parent);
        return missingAncestors;
    }

    private static void CleanupEmptyDirectories(List<string> createdDirs)
    {
        foreach (string dir in createdDirs)
        {
            TryDeleteIfEmpty(dir);
        }
    }

    private static void TryDeleteEmptySubtree(string rootDir)
    {
        if (!Directory.Exists(rootDir))
        {
            return;
        }

        List<string> allDirs = [.. Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories)];
        allDirs.Sort((left, right) => right.Length.CompareTo(left.Length));
        foreach (string dir in allDirs)
        {
            TryDeleteIfEmpty(dir);
        }

        TryDeleteIfEmpty(rootDir);
    }

    private static void TryDeleteIfEmpty(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath) && !Directory.EnumerateFileSystemEntries(directoryPath).Any())
            {
                Directory.Delete(directoryPath, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsAncestorOrDescendant(string fullSource, string fullTarget)
    {
        string srcWithSep = fullSource.EndsWith(Path.DirectorySeparatorChar)
            ? fullSource
            : fullSource + Path.DirectorySeparatorChar;
        string dstWithSep = fullTarget.EndsWith(Path.DirectorySeparatorChar)
            ? fullTarget
            : fullTarget + Path.DirectorySeparatorChar;

        return fullTarget.StartsWith(srcWithSep, RelativePathNormalizer.PathComparison)
            || fullSource.StartsWith(dstWithSep, RelativePathNormalizer.PathComparison);
    }

    private static bool IsCrossVolumeMoveError(IOException exception, string fullSource, string fullTarget)
    {
        if (exception.HResult == WIN32_ERROR_NOT_SAME_DEVICE || (exception.HResult & 0xFFFF) == UNIX_EXDEV)
        {
            return true;
        }

        string? sourceRoot = Path.GetPathRoot(fullSource);
        string? targetRoot = Path.GetPathRoot(fullTarget);
        return !string.Equals(sourceRoot, targetRoot, RelativePathNormalizer.PathComparison);
    }

    private sealed class MovedFileRecord
    {
        public string RelativePath { get; init; } = string.Empty;

        public string SourceFullPath { get; init; } = string.Empty;

        public string TargetFullPath { get; init; } = string.Empty;
    }

    private sealed class RollbackSummary
    {
        public int RestoredCount { get; set; }

        public int OverwrittenCount { get; set; }

        public List<string> SkippedFiles { get; } = [];
    }
}

/// <summary>
/// 工程目录迁移中止回滚时遇到原位置同名新文件的处理决策。
/// </summary>
public enum RollbackConflictDecision
{
    /// <summary>
    /// 用已迁移回滚的旧文件覆盖原位置新产生的文件。
    /// </summary>
    Overwrite,

    /// <summary>
    /// 保留原位置新产生的文件，跳过当前文件回滚（目标位置副本予以保留）。
    /// </summary>
    Skip,

    /// <summary>
    /// 对当前及后续全部同名冲突文件均执行覆盖。
    /// </summary>
    OverwriteAll,

    /// <summary>
    /// 对当前及后续全部同名冲突文件均执行跳过。
    /// </summary>
    SkipAll,
}

/// <summary>
/// 迁移回滚遇到原位置同名新文件时的冲突上下文信息。
/// </summary>
public sealed class RollbackConflictContext
{
    /// <summary>
    /// 相对工程根目录的 POSIX 文件路径。
    /// </summary>
    public string RelativePath { get; init; } = string.Empty;

    /// <summary>
    /// 原工程位置当前新产生文件的完整路径。
    /// </summary>
    public string SourceFilePath { get; init; } = string.Empty;

    /// <summary>
    /// 目标位置待恢复文件的完整路径。
    /// </summary>
    public string TargetFilePath { get; init; } = string.Empty;

    /// <summary>
    /// 原位置新文件的字节大小。
    /// </summary>
    public long ExistingSourceSizeBytes { get; init; }

    /// <summary>
    /// 待恢复文件的字节大小。
    /// </summary>
    public long MovedFileSizeBytes { get; init; }
}

/// <summary>
/// 受管工程目录迁移的可配置选项。
/// </summary>
public sealed class DirectoryMoveOptions
{
    /// <summary>
    /// 是否强制走逐文件迁移路径（默认 <c>false</c>，同卷优先走原子重命名）。
    /// </summary>
    public bool ForceFileByFile { get; set; }

    /// <summary>
    /// 中止回滚遇到原位置同名新文件时的决策回调；未提供时默认安全跳过（<see cref="RollbackConflictDecision.Skip"/>）。
    /// </summary>
    public Func<RollbackConflictContext, CancellationToken, ValueTask<RollbackConflictDecision>>? ResolveRollbackConflictAsync { get; set; }

    /// <summary>
    /// 逐文件迁移过程中的进度回调（已迁移数、总文件数、当前相对路径）。
    /// </summary>
    public Action<int, int, string>? OnProgress { get; set; }
}

/// <summary>
/// 受管工程目录迁移及异常回滚的结构化执行结果。
/// </summary>
public sealed class DirectoryMoveResult
{
    /// <summary>
    /// 指示迁移是否完整成功。
    /// </summary>
    public bool Succeeded { get; init; }

    /// <summary>
    /// 指示是否通过操作系统级原子目录重命名完成。
    /// </summary>
    public bool UsedAtomicMove { get; init; }

    /// <summary>
    /// 指示迁移是否因用户取消而中止。
    /// </summary>
    public bool WasCancelled { get; init; }

    /// <summary>
    /// 指示中途失败或取消后是否执行了已迁移文件回滚。
    /// </summary>
    public bool RolledBack { get; init; }

    /// <summary>
    /// 中止前或完成时累计迁移的文件数量（原子重命名时为 0）。
    /// </summary>
    public int MovedFileCount { get; init; }

    /// <summary>
    /// 回滚过程中成功恢复回原路径的文件数量。
    /// </summary>
    public int RestoredFileCount { get; init; }

    /// <summary>
    /// 回滚过程中经用户确认覆盖原位同名新文件的数量。
    /// </summary>
    public int RollbackOverwrittenCount { get; init; }

    /// <summary>
    /// 回滚过程中因存在原位同名新文件而选择跳过的文件相对路径列表。
    /// </summary>
    public IReadOnlyList<string> RollbackSkippedFiles { get; init; } = [];

    /// <summary>
    /// 失败或取消时的说明信息。
    /// </summary>
    public string? ErrorMessage { get; init; }
}
