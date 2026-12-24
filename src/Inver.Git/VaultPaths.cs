namespace Inver.Git;

/// <summary>
/// 统一计算基准库内部裸仓、元数据工作树与各工程上下文工作树的物理路径。
/// </summary>
public sealed class VaultPaths
{
    private const string BARE_REPO_DIR_NAME = "repo.git";
    private const string WORKTREES_DIR_NAME = "worktrees";
    private const string META_WORKTREE_DIR_NAME = "_meta";
    private const string PROJECTS_WORKTREE_DIR_NAME = "projects";
    private const string REGISTRY_FILE_NAME = "registry.json";
    private const string RELOCATIONS_FILE_NAME = "relocations.json";
    private const string VAULT_META_FILE_NAME = "vault.meta.json";

    /// <summary>
    /// 基于基准库根目录构造路径解析器。
    /// </summary>
    /// <param name="vaultRoot">本机基准库根目录绝对路径。</param>
    public VaultPaths(string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("基准库根目录不能为空。", nameof(vaultRoot));
        }

        VaultRoot = Path.GetFullPath(vaultRoot.Trim());
        BareRepoPath = Path.Combine(VaultRoot, BARE_REPO_DIR_NAME);
        WorktreesRoot = Path.Combine(VaultRoot, WORKTREES_DIR_NAME);
        MetaWorktreePath = Path.Combine(WorktreesRoot, META_WORKTREE_DIR_NAME);
        ProjectsWorktreesRoot = Path.Combine(WorktreesRoot, PROJECTS_WORKTREE_DIR_NAME);
        RegistryFilePath = Path.Combine(MetaWorktreePath, REGISTRY_FILE_NAME);
        RelocationsFilePath = Path.Combine(MetaWorktreePath, RELOCATIONS_FILE_NAME);
        VaultMetaFilePath = Path.Combine(MetaWorktreePath, VAULT_META_FILE_NAME);
    }

    /// <summary>
    /// 本机基准库根目录。
    /// </summary>
    public string VaultRoot { get; }

    /// <summary>
    /// 基准库 Git 裸仓路径（<c>repo.git</c>）。
    /// </summary>
    public string BareRepoPath { get; }

    /// <summary>
    /// 所有挂载工作树的父目录（<c>worktrees</c>）。
    /// </summary>
    public string WorktreesRoot { get; }

    /// <summary>
    /// <c>meta</c> 分支挂载的工作树目录（<c>worktrees/_meta</c>）。
    /// </summary>
    public string MetaWorktreePath { get; }

    /// <summary>
    /// 各受管工程上下文工作树的父目录（<c>worktrees/projects</c>）。
    /// </summary>
    public string ProjectsWorktreesRoot { get; }

    /// <summary>
    /// 共享注册表文件路径（<c>worktrees/_meta/registry.json</c>）。
    /// </summary>
    public string RegistryFilePath { get; }

    /// <summary>
    /// 跨设备工程迁移历史文件路径（<c>worktrees/_meta/relocations.json</c>）。
    /// </summary>
    public string RelocationsFilePath { get; }

    /// <summary>
    /// 基准库元信息文件路径（<c>worktrees/_meta/vault.meta.json</c>）。
    /// </summary>
    public string VaultMetaFilePath { get; }

    /// <summary>
    /// 解析指定受管工程的独立上下文工作树目录路径。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <returns>工作树绝对路径。</returns>
    public string GetProjectWorktreePath(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("受管工程 ID 不能为空。", nameof(projectId));
        }

        return Path.Combine(ProjectsWorktreesRoot, projectId.Trim());
    }
}
