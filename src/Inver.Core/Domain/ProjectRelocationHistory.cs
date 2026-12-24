using Inver.Core.Paths;

namespace Inver.Core.Domain;

/// <summary>
/// 保存在基准库 <c>meta</c> 分支独立文件 <c>relocations.json</c> 中的跨设备受管工程迁移历史台账。
/// </summary>
public sealed class ProjectRelocationHistory
{
    /// <summary>
    /// 当前迁移历史文件格式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 格式版本号。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 全量跨设备工程迁移轨迹列表（按发生时间升序排列）。
    /// </summary>
    public List<ProjectRelocationRecord> Entries { get; set; } = [];

    /// <summary>
    /// 向台账追加一条迁移记录并规范化路径、去重及排序。
    /// </summary>
    /// <param name="record">待追加的迁移记录。</param>
    public void AddRecord(ProjectRelocationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        ProjectRelocationRecord? normalized = NormalizeRecord(record);
        if (normalized is null)
        {
            return;
        }

        Entries.Add(normalized);
        Entries = MergeRecords(Entries, []);
    }

    /// <summary>
    /// 对当前迁移历史台账执行原地去重与时间升序排列。
    /// </summary>
    /// <returns>若存在重复或无效记录并被清理则返回 <c>true</c>。</returns>
    public bool Deduplicate()
    {
        List<ProjectRelocationRecord> deduplicated = MergeRecords(Entries, []);
        bool changed = deduplicated.Count != Entries.Count;
        Entries = deduplicated;
        return changed;
    }

    /// <summary>
    /// 按记录语义键对本地与远端迁移历史执行无损去重并集合并。
    /// </summary>
    /// <param name="local">本机迁移历史。</param>
    /// <param name="remote">基准远端迁移历史。</param>
    /// <param name="additionalRecords">可选的伴随合并生成的补充迁移轨迹（如并发移动 LWW 裁决记录）。</param>
    /// <returns>合并去重后的新迁移历史对象。</returns>
    public static ProjectRelocationHistory Merge(
        ProjectRelocationHistory local,
        ProjectRelocationHistory remote,
        IEnumerable<ProjectRelocationRecord>? additionalRecords = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        IEnumerable<ProjectRelocationRecord> secondary = additionalRecords is null
            ? local.Entries
            : local.Entries.Concat(additionalRecords);

        return new ProjectRelocationHistory
        {
            SchemaVersion = Math.Max(local.SchemaVersion, remote.SchemaVersion),
            Entries = MergeRecords(remote.Entries, secondary),
        };
    }

    /// <summary>
    /// 返回指定受管工程曾使用过的候选旧相对路径（按最近迁移优先排序），自动排除当前路径及已被其他活跃受管工程占用的路径。
    /// </summary>
    /// <param name="projectId">受管工程稳定标识。</param>
    /// <param name="currentRelPath">注册表记录的当前最新相对路径。</param>
    /// <param name="occupiedActiveRelPaths">所有其他活跃受管工程当前占用的相对路径集合。</param>
    /// <returns>按最新到最旧排列的候选旧相对路径列表。</returns>
    public IReadOnlyList<string> GetCandidateSourcePaths(
        string projectId,
        string currentRelPath,
        IEnumerable<string>? occupiedActiveRelPaths = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return [];
        }

        string normalizedCurrent = TryNormalizeRelPath(currentRelPath);
        HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(normalizedCurrent))
        {
            excluded.Add(normalizedCurrent);
        }

        if (occupiedActiveRelPaths is not null)
        {
            foreach (string rawOccupied in occupiedActiveRelPaths)
            {
                string occupied = TryNormalizeRelPath(rawOccupied);
                if (!string.IsNullOrEmpty(occupied) && !string.Equals(occupied, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    excluded.Add(occupied);
                }
            }
        }

        List<ProjectRelocationRecord> projectRecords =
        [
            .. Entries
                .Where(entry => string.Equals(entry.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(entry => entry.MovedAtUtc)
                .ThenByDescending(entry => entry.Revision),
        ];

        List<string> candidates = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string rawPath)
        {
            string normalized = TryNormalizeRelPath(rawPath);
            if (string.IsNullOrEmpty(normalized) || excluded.Contains(normalized))
            {
                return;
            }

            if (seen.Add(normalized))
            {
                candidates.Add(normalized);
            }
        }

        foreach (ProjectRelocationRecord record in projectRecords)
        {
            // 先检查 FromRelPath，再检查中间跳转产生过的 ToRelPath，确保多跳 A -> B -> C 任意停留点均可命中。
            TryAddCandidate(record.FromRelPath);
            TryAddCandidate(record.ToRelPath);
        }

        return candidates;
    }

    /// <summary>
    /// 当工作目录未命中当前注册表路径时，通过迁移历史反查对应的活跃受管工程（支持子目录前缀最长匹配）。
    /// </summary>
    /// <param name="normalizedTargetRelPath">已规范化的目标相对路径。</param>
    /// <param name="activeProjects">所有活跃受管工程集合。</param>
    /// <returns>匹配的受管工程及其命中的历史路径；无匹配时返回 <c>null</c>。</returns>
    public (ManagedProjectEntry Project, string MatchedHistoricalRelPath)? FindActiveProjectByHistoricalPath(
        string normalizedTargetRelPath,
        IEnumerable<ManagedProjectEntry> activeProjects)
    {
        ArgumentNullException.ThrowIfNull(activeProjects);
        string target = TryNormalizeRelPath(normalizedTargetRelPath);
        if (string.IsNullOrEmpty(target))
        {
            return null;
        }

        Dictionary<string, ManagedProjectEntry> activeById = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> activeCurrentPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (ManagedProjectEntry project in activeProjects)
        {
            if (project.Archived || string.IsNullOrWhiteSpace(project.Id))
            {
                continue;
            }

            activeById[project.Id] = project;
            string normalizedRel = TryNormalizeRelPath(project.RelPath);
            if (!string.IsNullOrEmpty(normalizedRel))
            {
                activeCurrentPaths.Add(normalizedRel);
            }
        }

        ManagedProjectEntry? bestProject = null;
        string? bestPath = null;
        int bestPathLength = -1;
        DateTimeOffset bestMovedAt = DateTimeOffset.MinValue;
        int bestRevision = int.MinValue;

        foreach (ProjectRelocationRecord record in Entries)
        {
            if (!activeById.TryGetValue(record.ProjectId, out ManagedProjectEntry? project))
            {
                continue;
            }

            string[] historicalPaths = [record.FromRelPath, record.ToRelPath];
            foreach (string rawCandidate in historicalPaths)
            {
                string candidate = TryNormalizeRelPath(rawCandidate);
                if (string.IsNullOrEmpty(candidate) || activeCurrentPaths.Contains(candidate))
                {
                    continue;
                }

                bool isMatch = string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith(candidate + "/", StringComparison.OrdinalIgnoreCase);
                if (!isMatch)
                {
                    continue;
                }

                bool isBetter = candidate.Length > bestPathLength
                    || (candidate.Length == bestPathLength && record.MovedAtUtc > bestMovedAt)
                    || (candidate.Length == bestPathLength && record.MovedAtUtc == bestMovedAt && record.Revision > bestRevision);
                if (isBetter)
                {
                    bestProject = project;
                    bestPath = candidate;
                    bestPathLength = candidate.Length;
                    bestMovedAt = record.MovedAtUtc;
                    bestRevision = record.Revision;
                }
            }
        }

        return bestProject is not null && bestPath is not null
            ? (bestProject, bestPath)
            : null;
    }

    private static List<ProjectRelocationRecord> MergeRecords(
        IEnumerable<ProjectRelocationRecord> primary,
        IEnumerable<ProjectRelocationRecord> secondary)
    {
        List<ProjectRelocationRecord> merged = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        void TryAppend(ProjectRelocationRecord raw)
        {
            ProjectRelocationRecord? normalized = NormalizeRecord(raw);
            if (normalized is null)
            {
                return;
            }

            string dedupKey = BuildDedupKey(normalized);
            if (seenKeys.Add(dedupKey))
            {
                merged.Add(normalized);
            }
        }

        foreach (ProjectRelocationRecord item in primary)
        {
            TryAppend(item);
        }

        foreach (ProjectRelocationRecord item in secondary)
        {
            TryAppend(item);
        }

        merged.Sort(CompareRecords);
        return merged;
    }

    private static int CompareRecords(ProjectRelocationRecord left, ProjectRelocationRecord right)
    {
        int timeCompare = left.MovedAtUtc.CompareTo(right.MovedAtUtc);
        if (timeCompare != 0)
        {
            return timeCompare;
        }

        int revCompare = left.Revision.CompareTo(right.Revision);
        if (revCompare != 0)
        {
            return revCompare;
        }

        int idCompare = string.Compare(left.ProjectId, right.ProjectId, StringComparison.OrdinalIgnoreCase);
        if (idCompare != 0)
        {
            return idCompare;
        }

        int fromCompare = string.Compare(left.FromRelPath, right.FromRelPath, StringComparison.OrdinalIgnoreCase);
        return fromCompare != 0
            ? fromCompare
            : string.Compare(left.ToRelPath, right.ToRelPath, StringComparison.OrdinalIgnoreCase);
    }

    private static ProjectRelocationRecord? NormalizeRecord(ProjectRelocationRecord source)
    {
        if (source is null || string.IsNullOrWhiteSpace(source.ProjectId))
        {
            return null;
        }

        string fromPath = TryNormalizeRelPath(source.FromRelPath);
        string toPath = TryNormalizeRelPath(source.ToRelPath);
        if (string.IsNullOrEmpty(fromPath)
            || string.IsNullOrEmpty(toPath)
            || string.Equals(fromPath, toPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ProjectRelocationRecord
        {
            ProjectId = source.ProjectId.Trim(),
            FromRelPath = fromPath,
            ToRelPath = toPath,
            Revision = source.Revision,
            MovedAtUtc = source.MovedAtUtc,
            DeviceId = source.DeviceId?.Trim() ?? string.Empty,
            DeviceName = source.DeviceName?.Trim() ?? string.Empty,
        };
    }

    private static string BuildDedupKey(ProjectRelocationRecord record) =>
        $"{record.ProjectId}|{record.FromRelPath}|{record.ToRelPath}|{record.Revision}|{record.MovedAtUtc.ToUnixTimeMilliseconds()}|{record.DeviceId}";

    private static string TryNormalizeRelPath(string rawRelPath)
    {
        if (string.IsNullOrWhiteSpace(rawRelPath))
        {
            return string.Empty;
        }

        try
        {
            return RelativePathNormalizer.NormalizeRelativePath(rawRelPath);
        }
        catch (ArgumentException)
        {
            return rawRelPath.Trim();
        }
    }
}

/// <summary>
/// 单次受管工程跨目录迁移的历史轨迹条目。
/// </summary>
public sealed class ProjectRelocationRecord
{
    /// <summary>
    /// 受管工程稳定标识（迁移前后保持不变）。
    /// </summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// 迁移前的规范化相对路径。
    /// </summary>
    public string FromRelPath { get; set; } = string.Empty;

    /// <summary>
    /// 迁移后的规范化相对路径。
    /// </summary>
    public string ToRelPath { get; set; } = string.Empty;

    /// <summary>
    /// 本次迁移对应的工程路径修订序号。
    /// </summary>
    public int Revision { get; set; }

    /// <summary>
    /// 迁移提交的 UTC 时间。
    /// </summary>
    public DateTimeOffset MovedAtUtc { get; set; }

    /// <summary>
    /// 发起本次迁移的设备唯一标识。
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 发起本次迁移的设备展示名称。
    /// </summary>
    public string DeviceName { get; set; } = string.Empty;
}
