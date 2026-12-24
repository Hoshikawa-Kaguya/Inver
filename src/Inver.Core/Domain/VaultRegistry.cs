using Inver.Core.Paths;

namespace Inver.Core.Domain;

/// <summary>
/// 保存在基准库 <c>meta</c> 分支中的跨设备共享受管工程注册表。
/// </summary>
public sealed class VaultRegistry
{
    /// <summary>
    /// 当前注册表格式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 注册表格式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 所有纳入管理的工程清单。
    /// </summary>
    public List<ManagedProjectEntry> Projects { get; set; } = [];

    /// <summary>
    /// 按规范化相对路径查找对应的受管工程条目。
    /// </summary>
    /// <param name="relativePath">相对路径（自动规范化后匹配）。</param>
    /// <returns>匹配的工程条目，不存在则返回 <c>null</c>。</returns>
    public ManagedProjectEntry? FindByRelativePath(string relativePath)
    {
        string normalized = RelativePathNormalizer.NormalizeRelativePath(relativePath);
        return Projects.FirstOrDefault(entry => RelativePathNormalizer.AreEquivalent(entry.RelPath, normalized));
    }

    /// <summary>
    /// 按受管工程 ID 查找对应的工程条目。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <returns>匹配的工程条目，不存在则返回 <c>null</c>。</returns>
    public ManagedProjectEntry? FindById(string projectId)
    {
        return Projects.FirstOrDefault(entry => string.Equals(entry.Id, projectId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 按规范化相对路径（忽略大小写与斜杠差异）及受管工程 ID 对当前清单执行原地防重与排序。
    /// </summary>
    /// <returns>若存在重复条目并被折叠则返回 <c>true</c>。</returns>
    public bool Deduplicate()
    {
        (List<ManagedProjectEntry> deduplicated, _) = MergeEntries(Projects, []);
        bool changed = deduplicated.Count != Projects.Count;
        Projects = deduplicated;
        return changed;
    }

    /// <summary>
    /// 按受管工程稳定 ID（优先）与相对路径合并本地与远端工程注册表；同一工程在不同设备发生离线并发迁移时按较新更新时间（LWW）裁决。
    /// </summary>
    /// <param name="local">本机工程注册表。</param>
    /// <param name="remote">基准远端工程注册表。</param>
    /// <returns>去重并按相对路径升序排列的新注册表实例。</returns>
    public static VaultRegistry Merge(VaultRegistry local, VaultRegistry remote)
    {
        VaultRegistryMergeResult result = MergeWithRelocations(local, remote);
        return result.Registry;
    }

    /// <summary>
    /// 合并本地与远端工程注册表，并返回因同一工程路径更新或并发离线迁移裁决而衍生的迁移轨迹记录，以便同步写入 <c>relocations.json</c>。
    /// </summary>
    /// <param name="local">本机工程注册表。</param>
    /// <param name="remote">基准远端工程注册表。</param>
    /// <returns>合并后的注册表与衍生迁移轨迹集合。</returns>
    public static VaultRegistryMergeResult MergeWithRelocations(VaultRegistry local, VaultRegistry remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        (List<ManagedProjectEntry> mergedProjects, List<ProjectRelocationRecord> syntheticRelocations) =
            MergeEntries(remote.Projects, local.Projects);

        return new VaultRegistryMergeResult
        {
            Registry = new VaultRegistry
            {
                SchemaVersion = Math.Max(local.SchemaVersion, remote.SchemaVersion),
                Projects = mergedProjects,
            },
            SyntheticRelocations = syntheticRelocations,
        };
    }

    private static (List<ManagedProjectEntry> Projects, List<ProjectRelocationRecord> SyntheticRelocations) MergeEntries(
        IEnumerable<ManagedProjectEntry> primaryEntries,
        IEnumerable<ManagedProjectEntry> secondaryEntries)
    {
        List<ManagedProjectEntry> merged = [];
        List<ProjectRelocationRecord> syntheticRelocations = [];
        Dictionary<string, int> indexById = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> indexByRelPath = new(StringComparer.OrdinalIgnoreCase);

        void AddOrMerge(ManagedProjectEntry raw)
        {
            if (raw is null)
            {
                return;
            }

            ManagedProjectEntry normalized = NormalizeEntry(raw);
            int existingIndex = FindExistingIndex(normalized, indexById, indexByRelPath);
            if (existingIndex < 0)
            {
                int newIndex = merged.Count;
                merged.Add(normalized);
                RegisterKeys(normalized, newIndex, indexById, indexByRelPath);
                return;
            }

            (ManagedProjectEntry combined, ProjectRelocationRecord? syntheticRecord) =
                CombineEntries(merged[existingIndex], normalized);
            merged[existingIndex] = combined;
            if (syntheticRecord is not null)
            {
                syntheticRelocations.Add(syntheticRecord);
            }

            RegisterKeys(normalized, existingIndex, indexById, indexByRelPath);
            RegisterKeys(combined, existingIndex, indexById, indexByRelPath);
        }

        foreach (ManagedProjectEntry entry in primaryEntries)
        {
            AddOrMerge(entry);
        }

        foreach (ManagedProjectEntry entry in secondaryEntries)
        {
            AddOrMerge(entry);
        }

        merged.Sort((left, right) => string.Compare(left.RelPath, right.RelPath, StringComparison.OrdinalIgnoreCase));
        return (merged, syntheticRelocations);
    }

    private static int FindExistingIndex(
        ManagedProjectEntry entry,
        Dictionary<string, int> indexById,
        Dictionary<string, int> indexByRelPath)
    {
        // 稳定 ID 优先匹配：保证同一受管工程跨目录迁移后在双端合并时归并为一个条目而非分裂重复。
        if (!string.IsNullOrWhiteSpace(entry.Id)
            && indexById.TryGetValue(entry.Id, out int idIndex))
        {
            return idIndex;
        }

        if (!string.IsNullOrWhiteSpace(entry.RelPath)
            && indexByRelPath.TryGetValue(entry.RelPath, out int relIndex))
        {
            return relIndex;
        }

        return -1;
    }

    private static void RegisterKeys(
        ManagedProjectEntry entry,
        int index,
        Dictionary<string, int> indexById,
        Dictionary<string, int> indexByRelPath)
    {
        if (!string.IsNullOrWhiteSpace(entry.Id))
        {
            indexById[entry.Id] = index;
        }

        if (!string.IsNullOrWhiteSpace(entry.RelPath))
        {
            indexByRelPath[entry.RelPath] = index;
        }
    }

    private static ManagedProjectEntry NormalizeEntry(ManagedProjectEntry source)
    {
        string relPath = TryNormalizeRelPath(source.RelPath);
        string id = string.IsNullOrWhiteSpace(source.Id) && !string.IsNullOrWhiteSpace(relPath)
            ? ProjectIdGenerator.Generate(relPath)
            : source.Id.Trim();
        string displayName = string.IsNullOrWhiteSpace(source.DisplayName) && !string.IsNullOrWhiteSpace(relPath)
            ? relPath.Split('/').Last()
            : source.DisplayName.Trim();
        string branch = string.IsNullOrWhiteSpace(source.Branch) && !string.IsNullOrWhiteSpace(id)
            ? ProjectIdGenerator.GetContextBranchName(id)
            : source.Branch.Trim();

        return new ManagedProjectEntry
        {
            Id = id,
            RelPath = relPath,
            DisplayName = displayName,
            RepoUrl = string.IsNullOrWhiteSpace(source.RepoUrl) ? null : source.RepoUrl.Trim(),
            Branch = branch,
            Initialized = source.Initialized,
            CreatedAtUtc = source.CreatedAtUtc,
            Archived = source.Archived,
            RelPathRevision = Math.Max(0, source.RelPathRevision),
            RelPathUpdatedAtUtc = source.RelPathUpdatedAtUtc,
        };
    }

    private static (ManagedProjectEntry Entry, ProjectRelocationRecord? SyntheticRelocation) CombineEntries(
        ManagedProjectEntry preferred,
        ManagedProjectEntry incoming)
    {
        // 若两份记录因手工编辑出现 ID 差异但指向同一相对路径，优先保留已初始化的条目，避免孤立已有 ctx/<id> 分支。
        bool preferIncomingIdentity = !preferred.Initialized && incoming.Initialized;
        ManagedProjectEntry identitySource = preferIncomingIdentity ? incoming : preferred;
        ManagedProjectEntry fallbackSource = preferIncomingIdentity ? preferred : incoming;

        bool incomingWinsPath = DoesIncomingWinPath(preferred, incoming);
        ManagedProjectEntry pathWinner = incomingWinsPath ? incoming : preferred;
        ManagedProjectEntry pathLoser = incomingWinsPath ? preferred : incoming;

        string finalId = string.IsNullOrWhiteSpace(identitySource.Id) ? fallbackSource.Id : identitySource.Id;
        string finalRelPath = string.IsNullOrWhiteSpace(pathWinner.RelPath) ? pathLoser.RelPath : pathWinner.RelPath;
        string finalDisplayName = string.IsNullOrWhiteSpace(pathWinner.DisplayName)
            ? pathLoser.DisplayName
            : pathWinner.DisplayName;

        ProjectRelocationRecord? syntheticRelocation = null;
        if (!string.IsNullOrWhiteSpace(finalId)
            && !string.IsNullOrWhiteSpace(pathLoser.RelPath)
            && !string.IsNullOrWhiteSpace(finalRelPath)
            && !string.Equals(pathLoser.RelPath, finalRelPath, StringComparison.OrdinalIgnoreCase))
        {
            syntheticRelocation = new ProjectRelocationRecord
            {
                ProjectId = finalId,
                FromRelPath = pathLoser.RelPath,
                ToRelPath = finalRelPath,
                Revision = Math.Max(pathWinner.RelPathRevision, Math.Max(pathLoser.RelPathRevision, 1)),
                MovedAtUtc = pathWinner.RelPathUpdatedAtUtc ?? DateTimeOffset.UtcNow,
            };
        }

        ManagedProjectEntry combined = new()
        {
            Id = finalId,
            RelPath = finalRelPath,
            DisplayName = finalDisplayName,
            RepoUrl = identitySource.RepoUrl ?? fallbackSource.RepoUrl,
            Branch = string.IsNullOrWhiteSpace(identitySource.Branch) ? fallbackSource.Branch : identitySource.Branch,
            Initialized = preferred.Initialized || incoming.Initialized,
            CreatedAtUtc = PickEarlierTimestamp(preferred.CreatedAtUtc, incoming.CreatedAtUtc),
            Archived = preferred.Archived && incoming.Archived,
            RelPathRevision = Math.Max(pathWinner.RelPathRevision, pathLoser.RelPathRevision),
            RelPathUpdatedAtUtc = pathWinner.RelPathUpdatedAtUtc ?? pathLoser.RelPathUpdatedAtUtc,
        };

        return (combined, syntheticRelocation);
    }

    private static bool DoesIncomingWinPath(ManagedProjectEntry preferred, ManagedProjectEntry incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming.RelPath))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(preferred.RelPath))
        {
            return true;
        }

        if (string.Equals(preferred.RelPath, incoming.RelPath, StringComparison.OrdinalIgnoreCase))
        {
            return incoming.RelPathRevision > preferred.RelPathRevision;
        }

        // LWW 裁决：优先比较路径更新时间戳（非空胜过空，较晚胜过较早），时间相同时比较修订号，再回退 preferred（远端）。
        switch ((preferred.RelPathUpdatedAtUtc, incoming.RelPathUpdatedAtUtc))
        {
            case (DateTimeOffset prefTime, DateTimeOffset incTime) when incTime != prefTime:
                return incTime > prefTime;
            case (null, not null):
                return true;
            case (not null, null):
                return false;
            default:
                return incoming.RelPathRevision > preferred.RelPathRevision;
        }
    }

    private static DateTimeOffset PickEarlierTimestamp(DateTimeOffset left, DateTimeOffset right)
    {
        if (left == default)
        {
            return right;
        }

        if (right == default)
        {
            return left;
        }

        return left <= right ? left : right;
    }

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
/// 注册表中的单个受管工程登记项。
/// </summary>
public sealed class ManagedProjectEntry
{
    /// <summary>
    /// 确定性生成的受管工程唯一短 ID。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 相对开发根目录的 POSIX 规范化路径（如 <c>Projects/Tool/ProcMaid</c>）。
    /// </summary>
    public string RelPath { get; set; } = string.Empty;

    /// <summary>
    /// 面向界面展示的工程简称。
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 可选的代码远端参考地址（用于新设备一键补克隆缺失工程）。
    /// </summary>
    public string? RepoUrl { get; set; }

    /// <summary>
    /// 该工程在基准库中独占的孤儿分支名（如 <c>ctx/procmaid-a3f1c2</c>）。
    /// </summary>
    public string Branch { get; set; } = string.Empty;

    /// <summary>
    /// 指示该工程是否已完成上下文骨架或初始化落地。
    /// </summary>
    public bool Initialized { get; set; }

    /// <summary>
    /// 首次登记的 UTC 时间。
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// 指示该工程是否已归档停用。
    /// </summary>
    public bool Archived { get; set; }

    /// <summary>
    /// 相对路径的递增修订号（每次跨目录迁移加 1）。
    /// </summary>
    public int RelPathRevision { get; set; }

    /// <summary>
    /// 最近一次相对路径变更的 UTC 时间（未发生过迁移时为 <c>null</c>）。
    /// </summary>
    public DateTimeOffset? RelPathUpdatedAtUtc { get; set; }
}

/// <summary>
/// 工程注册表双向合并结果，附带因并发路径变更裁决而衍生的迁移轨迹记录。
/// </summary>
public sealed class VaultRegistryMergeResult
{
    /// <summary>
    /// 合并去重后的工程注册表。
    /// </summary>
    public VaultRegistry Registry { get; init; } = new();

    /// <summary>
    /// 合并期间针对双端不同路径裁决生成的补充迁移轨迹（应并入 <c>relocations.json</c> 防止落败设备失联）。
    /// </summary>
    public IReadOnlyList<ProjectRelocationRecord> SyntheticRelocations { get; init; } = [];
}
