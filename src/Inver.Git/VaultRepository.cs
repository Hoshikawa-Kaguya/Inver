using System.Globalization;
using System.Text.Json;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Sync;

namespace Inver.Git;

/// <summary>
/// 基准库核心引擎：托管单裸仓、<c>meta</c> 注册分支、每工程独立孤儿分支、本地 Worktree 及四方状态探测。
/// </summary>
public sealed class VaultRepository
{
    /// <summary>
    /// 自动后台同步基准远端工程注册表（<c>meta</c>）时的默认网络超时时间（15 秒）。
    /// </summary>
    public const int DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS = 15;

    private const string META_LOCK_KEY = "_meta";
    private const string REMOTE_ORIGIN_NAME = "origin";
    private const string ORIGIN_FETCH_REFSPEC = "+refs/heads/*:refs/remotes/origin/*";
    private const string DEFAULT_COMMITTER_EMAIL = "inver@local";
    private const int STATUS_INSPECT_MAX_PARALLELISM = 4;
    private static readonly int[] DeleteRetryDelaysMs = [100, 200, 300, 500, 800, 1000];
    private const string META_README_FILE_NAME = "README.md";
    private const string DEFAULT_VAULT_README_CONTENT =
        "# Inver Vault\n\n" +
        "This repository is an **Inver** Context Vault managed automatically by the `inver` CLI / TUI / MCP Server.\n\n" +
        "## Branch Topology\n\n" +
        "- `meta` — Default metadata branch (`README.md`, `registry.json`, `relocations.json`, `vault.meta.json`).\n" +
        "- `ctx/<project-id>` — Isolated orphan Context Space branch per Managed Project (`STATE.md`, `plans/`, `notes/`, `archive/`, `evidence/`, `secrets/*.invsec`).\n\n" +
        "## Notes\n\n" +
        "- Do not commit plaintext credentials into this repository; secrets under `secrets/*.invsec` are client-side E2EE encrypted (Argon2id + AES-256-GCM).\n" +
        "- Manage branches and sync state through `inver pull` / `inver push` / `inver sync` rather than editing branches directly.\n";

    private readonly LocalConfig _config;
    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 使用本机配置与 Git 依赖初始化基准库引擎。
    /// </summary>
    /// <param name="config">当前设备的本地配置。</param>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">可选的受管工程探测器；未提供时自动创建。</param>
    /// <param name="localization">可选多语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    public VaultRepository(
        LocalConfig config,
        GitCommandRunner git,
        RepoInspector? repoInspector = null,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(git);

        _config = config;
        _git = git;
        _loc = localization ?? LocalizationService.Default;
        _repoInspector = repoInspector ?? new RepoInspector(git, _loc);
        Paths = new VaultPaths(config.VaultPath);
    }

    /// <summary>
    /// 当前基准库的物理路径解析器。
    /// </summary>
    public VaultPaths Paths { get; }

    /// <summary>
    /// 指示当前基准库是否处于纯本地保密模式。
    /// </summary>
    public bool IsLocalOnlyMode =>
        _config.Mode == VaultMode.Local || string.IsNullOrWhiteSpace(_config.VaultRemote);

    /// <summary>
    /// 幂等初始化或打开基准库裸仓，配置可选远端并挂载 <c>meta</c> 工作树；已初始化时默认不访问网络以保证离线可用。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task InitializeVaultAsync(CancellationToken cancellationToken = default) =>
        InitializeVaultAsync(fetchRemote: false, cancellationToken);

    /// <summary>
    /// 幂等初始化或打开基准库裸仓，配置可选远端并挂载 <c>meta</c> 工作树。
    /// </summary>
    /// <param name="fetchRemote">是否强制从基准远端执行一次 fetch（例如首次 setup 校验远端连通性）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task InitializeVaultAsync(bool fetchRemote, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Paths.VaultRoot);
        Directory.CreateDirectory(Paths.WorktreesRoot);
        Directory.CreateDirectory(Paths.ProjectsWorktreesRoot);

        await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            META_LOCK_KEY,
            cancellationToken: cancellationToken);

        bool isNewBare = !Directory.Exists(Paths.BareRepoPath);
        bool metaMissing = !File.Exists(Path.Combine(Paths.MetaWorktreePath, ".git"));
        if (isNewBare)
        {
            await CreateBareRepositoryAsync(cancellationToken);
        }

        if (isNewBare || metaMissing || fetchRemote)
        {
            await ConfigureRemoteAsync(cancellationToken);
            await ConfigureBareLineEndingPolicyAsync(cancellationToken);
        }

        try
        {
            if (!IsLocalOnlyMode && (fetchRemote || isNewBare || metaMissing))
            {
                // 远端可能尚未包含任何分支（全新空裸仓），fetch 允许空返回。
                GitCommandResult fetchResult = await FetchBareOriginAsync(cancellationToken);
                if (!fetchResult.IsSuccess)
                {
                    throw new InvalidOperationException(
                        $"连接基准远端失败（{_config.VaultRemote}）: {fetchResult.StandardError.Trim()}");
                }
            }

            await EnsureMetaWorktreeReadyAsync(cancellationToken);
        }
        catch (InvalidOperationException ex)
            when (!isNewBare
                && !IsLocalOnlyMode
                && ex.Message.Contains("hash algorithm", StringComparison.OrdinalIgnoreCase))
        {
            if (!await IsUnpushedEmptyLocalVaultAsync(cancellationToken))
            {
                throw;
            }

            // 首次初始化若曾以不匹配的哈希算法（如本地 sha1 vs 远端 sha256）残留空裸仓且尚未产生任何工程数据，自动按远端格式重建。
            _ = await _git.RunAsync(
                ["--git-dir", Paths.BareRepoPath, "worktree", "remove", "--force", Paths.MetaWorktreePath],
                cancellationToken: cancellationToken);
            await DeleteDirectoryForcefullyAsync(
                Paths.MetaWorktreePath,
                allowEmptyDirResidue: true,
                cancellationToken);
            await DeleteOrQuarantineDirectoryAsync(Paths.BareRepoPath, cancellationToken);
            await CreateBareRepositoryAsync(cancellationToken);
            await ConfigureRemoteAsync(cancellationToken);
            await ConfigureBareLineEndingPolicyAsync(cancellationToken);
            (await FetchBareOriginAsync(cancellationToken)).EnsureSuccess("重建后同步基准远端");
            await EnsureMetaWorktreeReadyAsync(cancellationToken);
        }

        await SetBareHeadAsync($"refs/heads/{ProjectIdGenerator.META_BRANCH_NAME}", cancellationToken);
    }

    /// <summary>
    /// 探测基准远端当前声明的默认主分支名（<c>HEAD</c> 指向的分支）；若远端尚未绑定有效默认分支或处于纯本地模式，返回 <c>null</c>。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>远端默认分支短名（例如 <c>meta</c>），或 <c>null</c>。</returns>
    public async Task<string?> TryDetectRemoteDefaultBranchAsync(CancellationToken cancellationToken = default)
    {
        if (IsLocalOnlyMode || !Directory.Exists(Paths.BareRepoPath))
        {
            return null;
        }

        return await TryDetectRemoteHeadBranchAsync(cancellationToken);
    }

    /// <summary>
    /// 读取基准库 <c>meta</c> 分支中的跨设备共享工程注册表。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>受管工程注册表对象。</returns>
    public async Task<VaultRegistry> LoadRegistryAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(Paths.RegistryFilePath))
        {
            return new VaultRegistry();
        }

        string json = await File.ReadAllTextAsync(Paths.RegistryFilePath, InverFileStore.Utf8NoBom, cancellationToken);
        VaultRegistry registry = JsonSerializer.Deserialize<VaultRegistry>(json, InverJsonOptions.Default)
            ?? new VaultRegistry();
        _ = registry.Deduplicate();
        return registry;
    }

    /// <summary>
    /// 读取基准库 <c>meta</c> 分支中的跨设备工程迁移历史（<c>relocations.json</c>）；文件不存在时返回空台账。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>去重排序后的迁移历史对象。</returns>
    public async Task<ProjectRelocationHistory> LoadRelocationHistoryAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(Paths.RelocationsFilePath))
        {
            return new ProjectRelocationHistory();
        }

        string json = await File.ReadAllTextAsync(Paths.RelocationsFilePath, InverFileStore.Utf8NoBom, cancellationToken);
        ProjectRelocationHistory history = JsonSerializer.Deserialize<ProjectRelocationHistory>(json, InverJsonOptions.Default)
            ?? new ProjectRelocationHistory();
        history.Entries ??= [];
        _ = history.Deduplicate();
        return history;
    }

    /// <summary>
    /// 读取基准库 <c>meta</c> 分支中的基准库元信息。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>基准库元信息对象。</returns>
    public async Task<VaultMeta> LoadVaultMetaAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(Paths.VaultMetaFilePath))
        {
            return new VaultMeta();
        }

        string json = await File.ReadAllTextAsync(Paths.VaultMetaFilePath, InverFileStore.Utf8NoBom, cancellationToken);
        return JsonSerializer.Deserialize<VaultMeta>(json, InverJsonOptions.Default)
            ?? new VaultMeta();
    }

    /// <summary>
    /// 原子更新基准库 <c>meta</c> 分支中的 <c>vault.meta.json</c> 并提交，可选推送至基准远端。
    /// </summary>
    /// <param name="meta">更新后的基准库元信息。</param>
    /// <param name="commitMessage">提交说明。</param>
    /// <param name="pushMetaIfSynced">远端模式下是否顺手推送 <c>meta</c> 分支。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SaveVaultMetaAsync(
        VaultMeta meta,
        string commitMessage,
        bool pushMetaIfSynced = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);

        await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            META_LOCK_KEY,
            cancellationToken: cancellationToken);

        await EnsureMetaWorktreeReadyAsync(cancellationToken);
        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await TryFetchAndSyncMetaUnlockedAsync(cancellationToken);
        }

        await InverFileStore.WriteJsonAtomicAsync(Paths.VaultMetaFilePath, meta, cancellationToken);
        await CommitWorktreeIfChangedAsync(
            Paths.MetaWorktreePath,
            commitMessage,
            amendIfSingleRootCommit: false,
            cancellationToken: cancellationToken);

        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await PushBranchAsync(ProjectIdGenerator.META_BRANCH_NAME, cancellationToken);
        }
    }

    /// <summary>
    /// 按受管工程 ID 或路径解析已注册的工程条目，不存在时抛出 <see cref="KeyNotFoundException"/>。
    /// </summary>
    /// <param name="projectIdentifier">工程 ID、相对路径或本机绝对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>匹配的受管工程登记项。</returns>
    public Task<ManagedProjectEntry> ResolveRegisteredProjectAsync(
        string projectIdentifier,
        CancellationToken cancellationToken = default)
    {
        return ResolveRegisteredProjectOrThrowAsync(projectIdentifier, cancellationToken);
    }

    /// <summary>
    /// 向 <c>meta</c> 注册表登记一个新的受管工程（初始为待初始化状态）；若已存在则幂等返回现有条目。
    /// </summary>
    /// <param name="inputPath">相对开发根目录的路径或位于开发根目录内的绝对路径。</param>
    /// <param name="pushMetaIfSynced">远端模式下是否顺手推送 <c>meta</c> 分支。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已登记的受管工程条目。</returns>
    public async Task<ManagedProjectEntry> RegisterProjectAsync(
        string inputPath,
        bool pushMetaIfSynced = true,
        CancellationToken cancellationToken = default)
    {
        string normalizedRelPath = RelativePathNormalizer.ToRelativePath(_config.DevRoot, inputPath);
        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, normalizedRelPath);

        RepoGitState repoState = await _repoInspector.InspectAsync(localRepoPath, cancellationToken: cancellationToken);

        await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            META_LOCK_KEY,
            cancellationToken: cancellationToken);

        await EnsureMetaWorktreeReadyAsync(cancellationToken);
        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await TryFetchAndSyncMetaUnlockedAsync(cancellationToken);
        }

        VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry? existing = registry.FindByRelativePath(normalizedRelPath);
        if (existing is not null)
        {
            if (existing.Archived)
            {
                existing.Archived = false;
                await SaveRegistryAndCommitAsync(
                    registry,
                    $"inver: 重新启用受管工程 {normalizedRelPath}",
                    pushMetaIfSynced,
                    cancellationToken);
            }

            return existing;
        }

        string projectId = ProjectIdGenerator.Generate(normalizedRelPath);
        string displayName = normalizedRelPath.Split('/').Last();
        ManagedProjectEntry entry = new()
        {
            Id = projectId,
            RelPath = normalizedRelPath,
            DisplayName = displayName,
            RepoUrl = repoState.OriginUrl,
            Branch = ProjectIdGenerator.GetContextBranchName(projectId),
            Initialized = false,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Archived = false,
        };

        registry.Projects.Add(entry);
        await SaveRegistryAndCommitAsync(
            registry,
            $"inver: 纳管受管工程 {normalizedRelPath}",
            pushMetaIfSynced,
            cancellationToken);

        return entry;
    }

    /// <summary>
    /// 批量向工程注册表登记多个受管工程，在写入前先拉取并自愈合并远端 <c>meta</c>，提交一次后再统一推送。
    /// </summary>
    /// <param name="inputPaths">待纳管的工程相对路径或绝对路径集合。</param>
    /// <param name="pushMetaIfSynced">远端模式下是否先同步合并并在提交后推送 <c>meta</c> 分支。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次请求对应的已纳管受管工程条目列表（幂等去重）。</returns>
    public async Task<IReadOnlyList<ManagedProjectEntry>> RegisterProjectsAsync(
        IEnumerable<string> inputPaths,
        bool pushMetaIfSynced = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);

        List<string> uniqueRelPaths = [];
        HashSet<string> seenRelPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string rawPath in inputPaths)
        {
            string normalizedRelPath = RelativePathNormalizer.ToRelativePath(_config.DevRoot, rawPath);
            if (seenRelPaths.Add(normalizedRelPath))
            {
                uniqueRelPaths.Add(normalizedRelPath);
            }
        }

        if (uniqueRelPaths.Count == 0)
        {
            return [];
        }

        Dictionary<string, string?> originUrls = new(StringComparer.OrdinalIgnoreCase);
        foreach (string relPath in uniqueRelPaths)
        {
            string localRepoPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, relPath);
            RepoGitState repoState = await _repoInspector.InspectAsync(localRepoPath, cancellationToken: cancellationToken);
            originUrls[relPath] = repoState.OriginUrl;
        }

        await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            META_LOCK_KEY,
            cancellationToken: cancellationToken);

        await EnsureMetaWorktreeReadyAsync(cancellationToken);
        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await TryFetchAndSyncMetaUnlockedAsync(networkTimeout: null, cancellationToken);
        }

        VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
        List<ManagedProjectEntry> ensured = new(uniqueRelPaths.Count);
        int mutatedCount = 0;

        foreach (string normalizedRelPath in uniqueRelPaths)
        {
            ManagedProjectEntry? existing = registry.FindByRelativePath(normalizedRelPath);
            if (existing is not null)
            {
                if (existing.Archived)
                {
                    existing.Archived = false;
                    mutatedCount++;
                }

                if (string.IsNullOrWhiteSpace(existing.RepoUrl)
                    && originUrls.TryGetValue(normalizedRelPath, out string? detectedUrl)
                    && !string.IsNullOrWhiteSpace(detectedUrl))
                {
                    existing.RepoUrl = detectedUrl;
                    mutatedCount++;
                }

                ensured.Add(existing);
                continue;
            }

            string projectId = ProjectIdGenerator.Generate(normalizedRelPath);
            string displayName = normalizedRelPath.Split('/').Last();
            ManagedProjectEntry entry = new()
            {
                Id = projectId,
                RelPath = normalizedRelPath,
                DisplayName = displayName,
                RepoUrl = originUrls[normalizedRelPath],
                Branch = ProjectIdGenerator.GetContextBranchName(projectId),
                Initialized = false,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Archived = false,
            };
            registry.Projects.Add(entry);
            ensured.Add(entry);
            mutatedCount++;
        }

        if (mutatedCount > 0)
        {
            _ = registry.Deduplicate();
            string commitMessage = mutatedCount == 1
                ? $"inver: 纳管受管工程 {ensured[0].RelPath}"
                : $"inver: 批量纳管 {mutatedCount} 个受管工程";
            await InverFileStore.WriteJsonAtomicAsync(Paths.RegistryFilePath, registry, cancellationToken);
            _ = await CommitWorktreeIfChangedAsync(
                Paths.MetaWorktreePath,
                commitMessage,
                amendIfSingleRootCommit: false,
                cancellationToken: cancellationToken);
        }

        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await PushMetaWithRetryUnlockedAsync(cancellationToken);
        }

        return ensured;
    }

    /// <summary>
    /// 为指定受管工程创建独立孤儿分支、挂载独立 Worktree 并写入零 Token 空白规范骨架与首个代码锚点。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或相对路径。</param>
    /// <param name="initialStateMarkdown">可选自定义初始 <c>STATE.md</c> 文本。</param>
    /// <param name="pushIfSynced">远端模式下是否推送新孤儿分支与更新后的 <c>meta</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>初始化后的工作树绝对路径与初始清单。</returns>
    public async Task<(string WorktreePath, ProjectManifest Manifest)> InitializeProjectSpaceAsync(
        string projectIdentifier,
        string? initialStateMarkdown = null,
        bool pushIfSynced = true,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await ResolveRegisteredProjectOrThrowAsync(projectIdentifier, cancellationToken);
        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, project.RelPath);
        RepoGitState repoState = await _repoInspector.InspectAsync(localRepoPath, cancellationToken: cancellationToken);
        if (!repoState.IsValidGitRepo)
        {
            throw new InvalidOperationException(
                $"无法初始化工程上下文（{project.RelPath}）：{repoState.InvalidReason}");
        }

        string worktreePath = Paths.GetProjectWorktreePath(project.Id);

        await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken))
        {
            await EnsureOrphanBranchAndWorktreeAsync(project.Branch, worktreePath, cancellationToken);

            ProjectManifest manifest = new()
            {
                SchemaVersion = ProjectManifest.CURRENT_SCHEMA_VERSION,
                ProjectId = project.Id,
                RelPath = project.RelPath,
                Anchor = RepoInspector.BuildAnchor(
                    repoState,
                    _config.DeviceId,
                    _config.DeviceName,
                    allowDirty: repoState.IsDirty),
            };

            await ContextSpaceLayout.EnsureSkeletonAsync(
                worktreePath,
                manifest,
                project.DisplayName,
                initialStateMarkdown,
                cancellationToken);

            string shaLabel = repoState.IsUnborn ? "unborn" : repoState.ShortSha;
            await CommitWorktreeIfChangedAsync(
                worktreePath,
                $"inver: 初始化工程上下文 {project.RelPath} ({shaLabel})",
                amendIfSingleRootCommit: true,
                cancellationToken: cancellationToken);

            if (pushIfSynced && !IsLocalOnlyMode)
            {
                await PushBranchAsync(project.Branch, cancellationToken);
            }

            // 回写注册表标记该工程已完成初始化（同时补全最新的 origin URL）。
            await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
                Paths.VaultRoot,
                META_LOCK_KEY,
                cancellationToken: cancellationToken);

            if (pushIfSynced && !IsLocalOnlyMode)
            {
                await TryFetchAndSyncMetaUnlockedAsync(networkTimeout: null, cancellationToken);
            }

            VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
            ManagedProjectEntry? target = registry.FindById(project.Id);
            if (target is not null && (!target.Initialized || target.RepoUrl != repoState.OriginUrl))
            {
                target.Initialized = true;
                target.RepoUrl ??= repoState.OriginUrl;
                await SaveRegistryAndCommitAsync(
                    registry,
                    $"inver: 标记工程已完成初始化 {project.RelPath}",
                    pushIfSynced,
                    cancellationToken);
            }

            return (worktreePath, manifest);
        }
    }

    /// <summary>
    /// 发起受管工程跨目录迁移：在本机移动工程目录后保持 <c>ProjectId</c> 与 <c>ctx/&lt;project-id&gt;</c> 不变，
    /// 更新 <c>meta</c> 注册表与独立迁移历史 <c>relocations.json</c>，并同步刷新本机上下文清单路径。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID、当前相对路径或绝对路径。</param>
    /// <param name="targetPathInput">目标相对路径（或位于开发根目录内的绝对路径）。</param>
    /// <param name="moveOptions">可选的目录迁移与中止回滚冲突回调选项。</param>
    /// <param name="pushMetaIfSynced">远端模式下是否顺手推送 <c>meta</c>（及洁净上下文的 <c>manifest.json</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化迁移结果。</returns>
    public async Task<ProjectMoveOperationResult> MoveProjectAsync(
        string projectIdentifier,
        string targetPathInput,
        DirectoryMoveOptions? moveOptions = null,
        bool pushMetaIfSynced = true,
        CancellationToken cancellationToken = default)
    {
        string targetRelPath = RelativePathNormalizer.ToRelativePath(_config.DevRoot, targetPathInput);

        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            _ = await TrySyncMetaWithRemoteAsync(
                networkTimeout: TimeSpan.FromSeconds(DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                pushIfAhead: true,
                cancellationToken: cancellationToken);
        }

        VaultRegistry preRegistry = await LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry project = ResolveProjectFromRegistryOrThrow(preRegistry, projectIdentifier);
        string oldRelPath = RelativePathNormalizer.NormalizeRelativePath(project.RelPath);

        if (RelativePathNormalizer.AreEquivalent(oldRelPath, targetRelPath))
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                ErrorMessage = _loc.GetString("relocate.error.same_path"),
            };
        }

        if (RelativePathNormalizer.AreOverlappingOrNested(oldRelPath, targetRelPath))
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                ErrorMessage = _loc.GetString("relocate.error.nested_self"),
            };
        }

        ManagedProjectEntry? conflictingProject = preRegistry.Projects.FirstOrDefault(other =>
            !other.Archived
            && !string.Equals(other.Id, project.Id, StringComparison.OrdinalIgnoreCase)
            && RelativePathNormalizer.AreOverlappingOrNested(other.RelPath, targetRelPath));
        if (conflictingProject is not null)
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                ErrorMessage = _loc.Format("relocate.error.overlap_project", targetRelPath, conflictingProject.RelPath),
            };
        }

        string sourceLocalPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, oldRelPath);
        string targetLocalPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, targetRelPath);

        if (!Directory.Exists(sourceLocalPath))
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                ErrorMessage = _loc.Format("relocate.error.source_missing", oldRelPath),
            };
        }

        if (Directory.Exists(targetLocalPath) || File.Exists(targetLocalPath))
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                ErrorMessage = _loc.Format("relocate.error.target_exists", targetRelPath),
            };
        }

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        DirectoryMoveResult moveResult = await ProjectDirectoryMover.MoveAsync(
            sourceLocalPath,
            targetLocalPath,
            moveOptions,
            cancellationToken);
        if (!moveResult.Succeeded)
        {
            return new ProjectMoveOperationResult
            {
                Succeeded = false,
                Project = project,
                OldRelPath = oldRelPath,
                NewRelPath = targetRelPath,
                MoveResult = moveResult,
                ErrorMessage = moveResult.ErrorMessage ?? _loc.GetString("relocate.error.move_failed"),
            };
        }

        ManagedProjectEntry updatedEntry;
        await using (ProjectLock metaLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            META_LOCK_KEY,
            cancellationToken: cancellationToken))
        {
            await EnsureMetaWorktreeReadyAsync(cancellationToken);
            if (pushMetaIfSynced && !IsLocalOnlyMode)
            {
                await TryFetchAndSyncMetaUnlockedAsync(networkTimeout: null, cancellationToken);
            }

            VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
            ProjectRelocationHistory history = await LoadRelocationHistoryAsync(cancellationToken);
            ManagedProjectEntry target = registry.FindById(project.Id)
                ?? throw new KeyNotFoundException($"注册表中未找到受管工程: {project.Id}");

            string currentRecordedOld = RelativePathNormalizer.NormalizeRelativePath(target.RelPath);
            string oldLeaf = currentRecordedOld.Split('/').Last();
            string newLeaf = targetRelPath.Split('/').Last();
            DateTimeOffset movedAtUtc = DateTimeOffset.UtcNow;

            target.RelPath = targetRelPath;
            if (!string.Equals(oldLeaf, newLeaf, StringComparison.Ordinal))
            {
                target.DisplayName = newLeaf;
            }

            target.RelPathRevision = Math.Max(0, target.RelPathRevision) + 1;
            target.RelPathUpdatedAtUtc = movedAtUtc;

            history.AddRecord(new ProjectRelocationRecord
            {
                ProjectId = target.Id,
                FromRelPath = currentRecordedOld,
                ToRelPath = targetRelPath,
                Revision = target.RelPathRevision,
                MovedAtUtc = movedAtUtc,
                DeviceId = _config.DeviceId,
                DeviceName = _config.DeviceName,
            });

            _ = registry.Deduplicate();
            await InverFileStore.WriteJsonAtomicAsync(Paths.RegistryFilePath, registry, cancellationToken);
            await InverFileStore.WriteJsonAtomicAsync(Paths.RelocationsFilePath, history, cancellationToken);
            _ = await CommitWorktreeIfChangedAsync(
                Paths.MetaWorktreePath,
                $"inver: 迁移受管工程路径 {currentRecordedOld} -> {targetRelPath}",
                amendIfSingleRootCommit: false,
                cancellationToken: cancellationToken);

            if (pushMetaIfSynced && !IsLocalOnlyMode)
            {
                await PushMetaWithRetryUnlockedAsync(cancellationToken);
            }

            updatedEntry = target;
        }

        await TryUpdateManifestRelPathUnlockedAsync(updatedEntry, oldRelPath, targetRelPath, pushMetaIfSynced, cancellationToken);

        return new ProjectMoveOperationResult
        {
            Succeeded = true,
            Project = updatedEntry,
            OldRelPath = oldRelPath,
            NewRelPath = targetRelPath,
            MoveResult = moveResult,
        };
    }

    /// <summary>
    /// 在已持有工程锁的情况下，为远端同步检测到待迁移的受管工程落地本机磁盘目录移动。
    /// </summary>
    internal async Task<DirectoryMoveResult> ApplyPendingRelocationUnlockedAsync(
        ManagedProjectEntry project,
        RelocationState relocation,
        DirectoryMoveOptions? moveOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(relocation);

        string targetLocalPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, project.RelPath);
        if (!relocation.IsPending || string.IsNullOrWhiteSpace(relocation.SourceLocalPath))
        {
            return new DirectoryMoveResult
            {
                Succeeded = true,
                UsedAtomicMove = false,
            };
        }

        if (relocation.HasConflict)
        {
            return new DirectoryMoveResult
            {
                Succeeded = false,
                ErrorMessage = _loc.Format("status.pending_relocation.conflict_summary", relocation.SourceRelPath ?? string.Empty, project.RelPath),
            };
        }

        DirectoryMoveResult moveResult = await ProjectDirectoryMover.MoveAsync(
            relocation.SourceLocalPath,
            targetLocalPath,
            moveOptions,
            cancellationToken);
        if (!moveResult.Succeeded)
        {
            return moveResult;
        }

        return moveResult;
    }

    /// <summary>
    /// 确保指定受管工程的孤儿分支已在本机挂载为独立 Worktree（适用于新设备首次拉取已有工程上下文）。
    /// </summary>
    /// <param name="project">受管工程登记项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>挂载后的工作树绝对路径。</returns>
    public async Task<string> EnsureProjectWorktreeAsync(
        ManagedProjectEntry project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        string worktreePath = Paths.GetProjectWorktreePath(project.Id);
        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        await EnsureExistingBranchWorktreeAsync(project.Branch, worktreePath, cancellationToken);
        return worktreePath;
    }

    /// <summary>
    /// 从基准远端拉取最新分支引用、自愈合并本地 <c>meta</c> 工程注册表，并在本机 <c>meta</c> 领先时自动补推；纯本地模式下不执行网络操作。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task FetchVaultAsync(CancellationToken cancellationToken = default)
    {
        VaultMetaSyncResult result = await TrySyncMetaWithRemoteAsync(
            networkTimeout: null,
            pushIfAhead: true,
            cancellationToken: cancellationToken);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"拉取基准远端引用失败: {result.ErrorMessage}");
        }
    }

    /// <summary>
    /// 与基准远端执行非抛错的 <c>meta</c> 双向同步（拉取全部分支引用 + 自愈合并工程注册表 + 可选在本地领先时自动补推），适用于启动后台同步与离线降级场景。
    /// </summary>
    /// <param name="networkTimeout">可选网络超时；未提供时使用默认网络超时。</param>
    /// <param name="pushIfAhead">合并后若本地 <c>meta</c> 领先基准远端，是否自动补推 <c>meta</c> 分支。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化同步结果（网络不可达或推送失败均通过结果字段反馈，不抛出网络异常）。</returns>
    public async Task<VaultMetaSyncResult> TrySyncMetaWithRemoteAsync(
        TimeSpan? networkTimeout = null,
        bool pushIfAhead = true,
        CancellationToken cancellationToken = default)
    {
        if (IsLocalOnlyMode)
        {
            return new VaultMetaSyncResult
            {
                IsSuccess = true,
                SkippedLocalOnly = true,
            };
        }

        try
        {
            await using ProjectLock metaLock = await ProjectLock.AcquireAsync(
                Paths.VaultRoot,
                META_LOCK_KEY,
                timeout: networkTimeout ?? TimeSpan.FromSeconds(DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                cancellationToken: cancellationToken);

            GitCommandResult fetchResult = await FetchBareOriginAsync(networkTimeout, cancellationToken);
            if (!fetchResult.IsSuccess)
            {
                return new VaultMetaSyncResult
                {
                    IsSuccess = false,
                    ErrorMessage = FormatGitErrorDetail(fetchResult),
                };
            }

            string localMetaRef = $"refs/heads/{ProjectIdGenerator.META_BRANCH_NAME}";
            string remoteMetaRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{ProjectIdGenerator.META_BRANCH_NAME}";
            (string? beforeLocalSha, string? remoteSha) = await ResolveTwoRefsAsync(localMetaRef, remoteMetaRef, cancellationToken);

            if (Directory.Exists(Paths.MetaWorktreePath) && remoteSha is not null)
            {
                await SyncMetaBranchUnlockedAsync(cancellationToken);
            }

            (string? afterLocalSha, string? currentRemoteSha) = await ResolveTwoRefsAsync(localMetaRef, remoteMetaRef, cancellationToken);
            bool updatedFromRemote = !string.Equals(beforeLocalSha, afterLocalSha, StringComparison.OrdinalIgnoreCase);

            bool pushedToRemote = false;
            bool pushFailed = false;
            string? pushWarning = null;

            if (pushIfAhead && afterLocalSha is not null)
            {
                (int aheadCount, int _) = await ComputeBranchDivergenceAsync(
                    localBranchExists: true,
                    remoteBranchExists: currentRemoteSha is not null,
                    localRef: localMetaRef,
                    remoteRef: remoteMetaRef,
                    cancellationToken: cancellationToken);

                if (aheadCount > 0)
                {
                    GitCommandResult pushResult = await RunPushBranchAsync(
                        ProjectIdGenerator.META_BRANCH_NAME,
                        networkTimeout,
                        cancellationToken);
                    if (pushResult.IsSuccess)
                    {
                        pushedToRemote = true;
                    }
                    else
                    {
                        pushFailed = true;
                        pushWarning = FormatGitErrorDetail(pushResult);
                    }
                }
            }

            return new VaultMetaSyncResult
            {
                IsSuccess = true,
                MetaUpdatedFromRemote = updatedFromRemote,
                MetaPushedToRemote = pushedToRemote,
                MetaPushFailed = pushFailed,
                PushWarningMessage = pushWarning,
            };
        }
        catch (TimeoutException ex)
        {
            return new VaultMetaSyncResult
            {
                IsSuccess = false,
                ErrorMessage = ex.Message,
            };
        }
    }

    /// <summary>
    /// 已持有工程锁时由同程序集同步引擎复用的工作树挂载方法（不重复加锁）。
    /// </summary>
    internal async Task<string> EnsureExistingWorktreeUnlockedAsync(
        ManagedProjectEntry project,
        CancellationToken cancellationToken = default)
    {
        string worktreePath = Paths.GetProjectWorktreePath(project.Id);
        await EnsureExistingBranchWorktreeAsync(project.Branch, worktreePath, cancellationToken);
        return worktreePath;
    }

    /// <summary>
    /// 已持有工程锁时由同程序集同步引擎复用的工作树提交方法（不重复加锁）。
    /// </summary>
    internal Task<bool> CommitWorktreeUnlockedAsync(
        string worktreePath,
        string commitMessage,
        CancellationToken cancellationToken = default) =>
        CommitWorktreeIfChangedAsync(worktreePath, commitMessage, amendIfSingleRootCommit: false, cancellationToken);

    /// <summary>
    /// 将指定工程上下文分支推送至基准远端；纯本地模式下静默跳过。
    /// </summary>
    /// <param name="branchName">分支名（如 <c>meta</c> 或 <c>ctx/procmaid-a3f1c2</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task PushBranchAsync(string branchName, CancellationToken cancellationToken = default)
    {
        if (IsLocalOnlyMode)
        {
            return;
        }

        GitCommandResult pushResult = await RunPushBranchAsync(branchName, networkTimeout: null, cancellationToken);
        pushResult.EnsureSuccess($"推送基准库分支 {branchName}");
    }

    /// <summary>
    /// 提交指定工程上下文工作树中的当前改动（无改动时返回 <c>false</c>），并按需推送至基准远端。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="commitMessage">提交说明。</param>
    /// <param name="pushIfSynced">远端模式下是否顺手推送该工程孤儿分支。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若产生了新提交则返回 <c>true</c>。</returns>
    public async Task<bool> CommitProjectContextAsync(
        string projectId,
        string commitMessage,
        bool pushIfSynced = false,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await ResolveRegisteredProjectOrThrowAsync(projectId, cancellationToken);
        string worktreePath = Paths.GetProjectWorktreePath(project.Id);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        bool committed = await CommitWorktreeIfChangedAsync(
            worktreePath,
            commitMessage,
            amendIfSingleRootCommit: false,
            cancellationToken: cancellationToken);

        if (pushIfSynced && !IsLocalOnlyMode)
        {
            await PushBranchAsync(project.Branch, cancellationToken);
        }

        return committed;
    }

    /// <summary>
    /// 探测单个受管工程的完整四方状态（本机代码、代码远端、本机上下文、基准远端）。
    /// </summary>
    /// <param name="project">受管工程登记项。</param>
    /// <param name="fetchRemotes">是否在探测前先对基准远端与代码远端执行只读 fetch。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完整的四方状态快照。</returns>
    public async Task<FourWayStatus> InspectFourWayStatusAsync(
        ManagedProjectEntry project,
        bool fetchRemotes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (fetchRemotes && !IsLocalOnlyMode)
        {
            await FetchVaultAsync(cancellationToken);
        }

        string localRepoPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, project.RelPath);
        string worktreePath = Paths.GetProjectWorktreePath(project.Id);

        VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
        ProjectRelocationHistory history = await LoadRelocationHistoryAsync(cancellationToken);
        RelocationState relocation = DetectRelocationState(project, localRepoPath, registry, history);

        ContextGitState contextState = await InspectContextStateAsync(project, worktreePath, cancellationToken);
        string? anchorCommitSha = contextState.Manifest?.Anchor is { IsUnborn: false } anchor
            ? anchor.CommitSha
            : null;
        string inspectRepoPath = relocation.IsPending && !relocation.HasConflict && !string.IsNullOrWhiteSpace(relocation.SourceLocalPath)
            ? relocation.SourceLocalPath
            : localRepoPath;
        RepoGitState repoState = await _repoInspector.InspectAsync(
            inspectRepoPath,
            anchorCommitSha: anchorCommitSha,
            fetchRemote: fetchRemotes,
            cancellationToken: cancellationToken);

        return FourWayStatusEvaluator.Evaluate(
            project,
            localRepoPath,
            worktreePath,
            repoState,
            contextState,
            _config.DeviceId,
            IsLocalOnlyMode,
            _loc,
            relocation);
    }

    /// <summary>
    /// 批量探测工程注册表中所有活跃受管工程的四方状态。
    /// </summary>
    /// <param name="fetchRemotes">是否在探测前同时对基准远端与各工程代码远端执行只读 fetch。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按相对路径排序的四方状态列表。</returns>
    public Task<IReadOnlyList<FourWayStatus>> InspectAllStatusesAsync(
        bool fetchRemotes = false,
        CancellationToken cancellationToken = default) =>
        InspectAllStatusesAsync(
            fetchVault: fetchRemotes,
            fetchCodeRemotes: fetchRemotes,
            cancellationToken: cancellationToken);

    /// <summary>
    /// 批量探测工程注册表中所有活跃受管工程的四方状态，支持独立控制是否同步基准远端与各工程代码远端。
    /// </summary>
    /// <param name="fetchVault">是否在探测前先同步基准远端（<c>meta</c> 工程注册表与全部上下文远端引用）。</param>
    /// <param name="fetchCodeRemotes">是否在探测各工程时对其代码远端执行只读 <c>git fetch</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按相对路径排序的四方状态列表。</returns>
    public async Task<IReadOnlyList<FourWayStatus>> InspectAllStatusesAsync(
        bool fetchVault,
        bool fetchCodeRemotes,
        CancellationToken cancellationToken = default)
    {
        if (fetchVault && !IsLocalOnlyMode)
        {
            await FetchVaultAsync(cancellationToken);
        }

        VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
        ProjectRelocationHistory history = await LoadRelocationHistoryAsync(cancellationToken);
        HashSet<string>? enabledFilter = _config.EnabledProjects.Count > 0
            ? new HashSet<string>(_config.EnabledProjects, StringComparer.OrdinalIgnoreCase)
            : null;

        List<ManagedProjectEntry> activeProjects =
        [
            .. registry.Projects
                .Where(entry => !entry.Archived)
                .Where(entry => enabledFilter is null || enabledFilter.Contains(entry.Id))
                .OrderBy(entry => entry.RelPath, StringComparer.OrdinalIgnoreCase),
        ];

        FourWayStatus[] results = new FourWayStatus[activeProjects.Count];
        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = STATUS_INSPECT_MAX_PARALLELISM,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, activeProjects.Count),
            parallelOptions,
            async (index, ct) =>
            {
                ManagedProjectEntry project = activeProjects[index];
                string localRepoPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, project.RelPath);
                string worktreePath = Paths.GetProjectWorktreePath(project.Id);
                RelocationState relocation = DetectRelocationState(project, localRepoPath, registry, history);

                ContextGitState contextState = await InspectContextStateAsync(project, worktreePath, ct);
                string? anchorCommitSha = contextState.Manifest?.Anchor is { IsUnborn: false } anchor
                    ? anchor.CommitSha
                    : null;
                string inspectRepoPath = relocation.IsPending && !relocation.HasConflict && !string.IsNullOrWhiteSpace(relocation.SourceLocalPath)
                    ? relocation.SourceLocalPath
                    : localRepoPath;
                RepoGitState repoState = await _repoInspector.InspectAsync(
                    inspectRepoPath,
                    anchorCommitSha: anchorCommitSha,
                    fetchRemote: fetchCodeRemotes,
                    cancellationToken: ct);

                results[index] = FourWayStatusEvaluator.Evaluate(
                    project,
                    localRepoPath,
                    worktreePath,
                    repoState,
                    contextState,
                    _config.DeviceId,
                    IsLocalOnlyMode,
                    _loc,
                    relocation);
            });

        return results;
    }

    private ManagedProjectEntry ResolveProjectFromRegistryOrThrow(VaultRegistry registry, string projectIdentifier)
    {
        ManagedProjectEntry? byId = registry.FindById(projectIdentifier);
        if (byId is not null)
        {
            return byId;
        }

        string relPath = RelativePathNormalizer.ToRelativePath(_config.DevRoot, projectIdentifier);
        ManagedProjectEntry? byPath = registry.FindByRelativePath(relPath);
        if (byPath is not null)
        {
            return byPath;
        }

        throw new KeyNotFoundException($"注册表中未找到受管工程: {projectIdentifier}");
    }

    private RelocationState DetectRelocationState(
        ManagedProjectEntry project,
        string currentLocalRepoPath,
        VaultRegistry registry,
        ProjectRelocationHistory history)
    {
        if (history.Entries.Count == 0)
        {
            return new RelocationState();
        }

        IEnumerable<string> occupiedPaths = registry.Projects
            .Where(other => !other.Archived && !string.Equals(other.Id, project.Id, StringComparison.OrdinalIgnoreCase))
            .Select(other => other.RelPath);

        IReadOnlyList<string> candidates = history.GetCandidateSourcePaths(project.Id, project.RelPath, occupiedPaths);
        if (candidates.Count == 0)
        {
            return new RelocationState();
        }

        string? foundRelPath = null;
        string? foundFullPath = null;
        foreach (string candidateRel in candidates)
        {
            string candidateFull = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, candidateRel);
            if (Directory.Exists(candidateFull))
            {
                foundRelPath = candidateRel;
                foundFullPath = candidateFull;
                break;
            }
        }

        if (foundRelPath is null || foundFullPath is null)
        {
            return new RelocationState();
        }

        bool currentExists = Directory.Exists(currentLocalRepoPath);
        return new RelocationState
        {
            IsPending = true,
            HasConflict = currentExists,
            SourceRelPath = foundRelPath,
            SourceLocalPath = foundFullPath,
        };
    }

    private async Task TryUpdateManifestRelPathUnlockedAsync(
        ManagedProjectEntry project,
        string oldRelPath,
        string newRelPath,
        bool pushIfSynced,
        CancellationToken cancellationToken)
    {
        string worktreePath = Paths.GetProjectWorktreePath(project.Id);
        if (!Directory.Exists(worktreePath) || !File.Exists(Path.Combine(worktreePath, ".git")))
        {
            return;
        }

        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        if (manifest is null || string.Equals(manifest.RelPath, newRelPath, StringComparison.Ordinal))
        {
            return;
        }

        GitCommandResult preStatus = await _git.RunAsync(
            ["-C", worktreePath, "status", "--porcelain=v1"],
            cancellationToken: cancellationToken);
        bool wasClean = preStatus.IsSuccess && string.IsNullOrWhiteSpace(preStatus.StandardOutput);

        manifest.RelPath = newRelPath;
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);

        // 若上下文工作树原本干净，仅将 manifest.json 路径更新单独提交（并按需推送），确保迁移后本机与远端均保持 Aligned 而不夹带用户草稿。
        if (!wasClean)
        {
            return;
        }

        GitCommandResult addManifest = await _git.RunAsync(
            ["-C", worktreePath, "add", "--", ContextSpaceLayout.MANIFEST_FILE_NAME],
            cancellationToken: cancellationToken);
        if (!addManifest.IsSuccess)
        {
            return;
        }

        GitCommandResult commitManifest = await _git.RunAsync(
            [
                "-C", worktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "commit", "-m", $"inver: 更新工程迁移路径 {oldRelPath} -> {newRelPath}",
            ],
            cancellationToken: cancellationToken);
        if (!commitManifest.IsSuccess || !pushIfSynced || IsLocalOnlyMode)
        {
            return;
        }

        string localRef = $"refs/heads/{project.Branch}";
        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";
        (string? localSha, string? remoteSha) = await ResolveTwoRefsAsync(localRef, remoteRef, cancellationToken);
        (_, int behind) = await ComputeBranchDivergenceAsync(
            localSha is not null,
            remoteSha is not null,
            localRef,
            remoteRef,
            cancellationToken);
        if (behind == 0)
        {
            _ = await RunPushBranchAsync(project.Branch, networkTimeout: null, cancellationToken);
        }
    }

    private async Task<ManagedProjectEntry> ResolveRegisteredProjectOrThrowAsync(
        string projectIdentifier,
        CancellationToken cancellationToken)
    {
        VaultRegistry registry = await LoadRegistryAsync(cancellationToken);
        ManagedProjectEntry? byId = registry.FindById(projectIdentifier);
        if (byId is not null)
        {
            return byId;
        }

        string relPath = RelativePathNormalizer.ToRelativePath(_config.DevRoot, projectIdentifier);
        ManagedProjectEntry? byPath = registry.FindByRelativePath(relPath);
        if (byPath is not null)
        {
            return byPath;
        }

        throw new KeyNotFoundException($"注册表中未找到受管工程: {projectIdentifier}");
    }

    private async Task ConfigureRemoteAsync(CancellationToken cancellationToken)
    {
        GitCommandResult getUrl = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "remote", "get-url", REMOTE_ORIGIN_NAME],
            cancellationToken: cancellationToken);

        if (IsLocalOnlyMode)
        {
            if (getUrl.IsSuccess)
            {
                GitCommandResult removeRes = await _git.RunAsync(
                    ["--git-dir", Paths.BareRepoPath, "remote", "remove", REMOTE_ORIGIN_NAME],
                    cancellationToken: cancellationToken);
                removeRes.EnsureSuccess("移除纯本地模式的基准远端配置");
            }

            return;
        }

        // SAFE: IsLocalOnlyMode 已排除了 VaultRemote 为空的情况。
        string remoteUrl = _config.VaultRemote!.Trim();
        switch (getUrl.IsSuccess)
        {
            case false:
                (await _git.RunAsync(
                    ["--git-dir", Paths.BareRepoPath, "remote", "add", REMOTE_ORIGIN_NAME, remoteUrl],
                    cancellationToken: cancellationToken))
                    .EnsureSuccess("添加基准远端");
                break;

            case true when !string.Equals(getUrl.StandardOutput.Trim(), remoteUrl, StringComparison.Ordinal):
                (await _git.RunAsync(
                    ["--git-dir", Paths.BareRepoPath, "remote", "set-url", REMOTE_ORIGIN_NAME, remoteUrl],
                    cancellationToken: cancellationToken))
                    .EnsureSuccess("更新基准远端地址");
                break;
        }

        // 裸仓默认可能不配置 refs/remotes/origin/* 映射，显式写入确保 fetch/ahead/behind 完整可用。
        GitCommandResult refspecRes = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "config", $"remote.{REMOTE_ORIGIN_NAME}.fetch", ORIGIN_FETCH_REFSPEC],
            cancellationToken: cancellationToken);
        refspecRes.EnsureSuccess("配置基准远端 fetch 映射");
    }

    private async Task ConfigureBareLineEndingPolicyAsync(CancellationToken cancellationToken)
    {
        // 基准库文档与 JSON 清单统一以 LF 持久化；关闭裸仓 autocrlf，避免 Windows 全局 core.autocrlf=true 在检出 worktree 时引入 CRLF 噪音。
        GitCommandResult autocrlfRes = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "config", "core.autocrlf", "false"],
            cancellationToken: cancellationToken);
        autocrlfRes.EnsureSuccess("配置基准库行尾策略");
    }

    private Task<GitCommandResult> FetchBareOriginAsync(CancellationToken cancellationToken) =>
        FetchBareOriginAsync(networkTimeout: null, cancellationToken);

    private Task<GitCommandResult> FetchBareOriginAsync(TimeSpan? networkTimeout, CancellationToken cancellationToken)
    {
        return _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "fetch", REMOTE_ORIGIN_NAME, "--prune"],
            timeout: networkTimeout ?? TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
    }

    private Task<GitCommandResult> RunPushBranchAsync(
        string branchName,
        TimeSpan? networkTimeout,
        CancellationToken cancellationToken)
    {
        return _git.RunAsync(
            [
                "--git-dir",
                Paths.BareRepoPath,
                "push",
                "-u",
                REMOTE_ORIGIN_NAME,
                $"refs/heads/{branchName}:refs/heads/{branchName}",
            ],
            timeout: networkTimeout ?? TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
    }

    private static string FormatGitErrorDetail(GitCommandResult result)
    {
        string err = result.StandardError.Trim();
        if (!string.IsNullOrEmpty(err))
        {
            return err;
        }

        string stdout = result.StandardOutput.Trim();
        return string.IsNullOrEmpty(stdout)
            ? $"git 退出码 {result.ExitCode}"
            : stdout;
    }

    private async Task EnsureMetaWorktreeReadyAsync(CancellationToken cancellationToken)
    {
        await EnsureOrphanBranchAndWorktreeAsync(
            ProjectIdGenerator.META_BRANCH_NAME,
            Paths.MetaWorktreePath,
            cancellationToken);

        bool createdInitialFiles = false;

        if (!File.Exists(Paths.RegistryFilePath))
        {
            VaultRegistry emptyRegistry = new();
            await InverFileStore.WriteJsonAtomicAsync(Paths.RegistryFilePath, emptyRegistry, cancellationToken);
            createdInitialFiles = true;
        }

        if (!File.Exists(Paths.VaultMetaFilePath))
        {
            VaultMeta meta = new()
            {
                SchemaVersion = VaultMeta.CURRENT_SCHEMA_VERSION,
                VaultId = $"vault-{Guid.NewGuid():N}"[..14],
                EncryptionEnabled = false,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            };
            await InverFileStore.WriteJsonAtomicAsync(Paths.VaultMetaFilePath, meta, cancellationToken);
            createdInitialFiles = true;
        }

        string metaReadmePath = Path.Combine(Paths.MetaWorktreePath, META_README_FILE_NAME);
        if (!File.Exists(metaReadmePath))
        {
            await InverFileStore.WriteTextAtomicAsync(metaReadmePath, DEFAULT_VAULT_README_CONTENT, cancellationToken);
            createdInitialFiles = true;
        }

        bool remoteMetaExists = !IsLocalOnlyMode
            && await RefExistsAsync($"refs/remotes/{REMOTE_ORIGIN_NAME}/{ProjectIdGenerator.META_BRANCH_NAME}", cancellationToken);

        if (createdInitialFiles)
        {
            await CommitWorktreeIfChangedAsync(
                Paths.MetaWorktreePath,
                "inver: 初始化基准库 meta 注册表",
                amendIfSingleRootCommit: true,
                cancellationToken: cancellationToken);
        }

        if (!IsLocalOnlyMode && (createdInitialFiles || !remoteMetaExists))
        {
            await PushBranchAsync(ProjectIdGenerator.META_BRANCH_NAME, cancellationToken);
        }
    }

    private async Task EnsureOrphanBranchAndWorktreeAsync(
        string branchName,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(worktreePath) && File.Exists(Path.Combine(worktreePath, ".git")))
        {
            return;
        }

        _ = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "worktree", "prune"],
            cancellationToken: cancellationToken);

        bool localExists = await RefExistsAsync($"refs/heads/{branchName}", cancellationToken);
        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{branchName}";
        bool remoteExists = await RefExistsAsync(remoteRef, cancellationToken);

        switch ((localExists, remoteExists))
        {
            case (false, true):
                (await _git.RunAsync(
                    ["--git-dir", Paths.BareRepoPath, "branch", "--track", branchName, remoteRef],
                    cancellationToken: cancellationToken))
                    .EnsureSuccess($"基于基准远端创建跟踪分支 {branchName}");
                break;

            case (false, false):
                await CreateOrphanBranchRefAsync(branchName, cancellationToken);
                break;
        }

        string? parentDir = Path.GetDirectoryName(worktreePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        GitCommandResult addWorktree = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "worktree", "add", worktreePath, branchName],
            cancellationToken: cancellationToken);
        addWorktree.EnsureSuccess($"挂载工作树 {branchName}");
    }

    private async Task EnsureExistingBranchWorktreeAsync(
        string branchName,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(worktreePath) && File.Exists(Path.Combine(worktreePath, ".git")))
        {
            return;
        }

        bool localExists = await RefExistsAsync($"refs/heads/{branchName}", cancellationToken);
        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{branchName}";
        bool remoteExists = await RefExistsAsync(remoteRef, cancellationToken);
        if (!localExists && !remoteExists)
        {
            throw new InvalidOperationException($"基准库中尚不存在上下文分支 {branchName}，请先执行初始化。");
        }

        await EnsureOrphanBranchAndWorktreeAsync(branchName, worktreePath, cancellationToken);
    }

    private async Task CreateOrphanBranchRefAsync(string branchName, CancellationToken cancellationToken)
    {
        // 通过空树与无父提交的 commit-tree 创建真正孤儿根提交，兼容全部 Git 版本且不干扰任何已有工作树。
        GitCommandResult treeResult = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "mktree"],
            standardInput: string.Empty,
            cancellationToken: cancellationToken);
        treeResult.EnsureSuccess("创建孤儿分支空树对象");
        string emptyTreeSha = treeResult.StandardOutput.Trim();

        List<string> commitArgs =
        [
            "--git-dir",
            Paths.BareRepoPath,
            "-c",
            $"user.name={GetCommitterName()}",
            "-c",
            $"user.email={DEFAULT_COMMITTER_EMAIL}",
            "commit-tree",
            emptyTreeSha,
            "-m",
            $"inver: 创建独立孤儿分支 {branchName}",
        ];

        GitCommandResult commitResult = await _git.RunAsync(commitArgs, cancellationToken: cancellationToken);
        commitResult.EnsureSuccess($"创建孤儿根提交 {branchName}");
        string rootCommitSha = commitResult.StandardOutput.Trim();

        GitCommandResult refResult = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "update-ref", $"refs/heads/{branchName}", rootCommitSha],
            cancellationToken: cancellationToken);
        refResult.EnsureSuccess($"写入孤儿分支引用 {branchName}");
    }

    private async Task<string?> TryDetectRemoteHeadBranchAsync(CancellationToken cancellationToken)
    {
        GitCommandResult lsResult = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "ls-remote", "--symref", REMOTE_ORIGIN_NAME, "HEAD"],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
        if (!lsResult.IsSuccess || string.IsNullOrWhiteSpace(lsResult.StandardOutput))
        {
            return null;
        }

        const string SYMREF_PREFIX = "ref: refs/heads/";
        foreach (string rawLine in lsResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.TrimEnd('\r');
            if (!line.StartsWith(SYMREF_PREFIX, StringComparison.Ordinal))
            {
                continue;
            }

            int tabIndex = line.IndexOf('\t');
            if (tabIndex > SYMREF_PREFIX.Length)
            {
                return line[SYMREF_PREFIX.Length..tabIndex].Trim();
            }
        }

        return null;
    }

    private async Task CreateBareRepositoryAsync(CancellationToken cancellationToken)
    {
        if (IsLocalOnlyMode)
        {
            GitCommandResult initResult = await _git.RunAsync(
                ["init", "--bare", "-b", ProjectIdGenerator.META_BRANCH_NAME, Paths.BareRepoPath],
                cancellationToken: cancellationToken);
            initResult.EnsureSuccess("初始化基准库裸仓");
            return;
        }

        // 远端同步模式通过 git clone --bare 自动协商并匹配远端对象哈希算法（同时兼容 SHA-1 与 SHA-256 空仓及非空仓）。
        string remoteUrl = _config.VaultRemote!.Trim(); // SAFE: IsLocalOnlyMode 已排除 VaultRemote 为空的情况。
        GitCommandResult cloneResult = await _git.RunAsync(
            ["clone", "--bare", remoteUrl, Paths.BareRepoPath],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
        if (!cloneResult.IsSuccess)
        {
            throw new InvalidOperationException(
                $"连接基准远端失败（{remoteUrl}）: {cloneResult.StandardError.Trim()}");
        }

        // clone --bare 会把远端分支直接落入 refs/heads/*；先清掉未挂载工作树的本地分支头（对象包保留在 objects/），
        // 让后续 fetch 统一落入 refs/remotes/origin/*，各工程分支仅在真正检出工作树时按远端最新提交创建跟踪分支。
        await ClearLocalHeadRefsAsync(cancellationToken);
        await SetBareHeadAsync($"refs/heads/{ProjectIdGenerator.META_BRANCH_NAME}", cancellationToken);
    }

    private async Task ClearLocalHeadRefsAsync(CancellationToken cancellationToken)
    {
        GitCommandResult refsResult = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "for-each-ref", "--format=%(refname)", "refs/heads/"],
            cancellationToken: cancellationToken);
        if (!refsResult.IsSuccess || string.IsNullOrWhiteSpace(refsResult.StandardOutput))
        {
            return;
        }

        foreach (string rawRef in refsResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string fullRef = rawRef.Trim();
            if (string.IsNullOrEmpty(fullRef))
            {
                continue;
            }

            _ = await _git.RunAsync(
                ["--git-dir", Paths.BareRepoPath, "update-ref", "-d", fullRef],
                cancellationToken: cancellationToken);
        }
    }

    private async Task<bool> IsUnpushedEmptyLocalVaultAsync(CancellationToken cancellationToken)
    {
        GitCommandResult remoteRefs = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "for-each-ref", "--count=1", $"refs/remotes/{REMOTE_ORIGIN_NAME}/"],
            cancellationToken: cancellationToken);
        if (remoteRefs.IsSuccess && !string.IsNullOrWhiteSpace(remoteRefs.StandardOutput))
        {
            return false;
        }

        GitCommandResult ctxRefs = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "for-each-ref", "--count=1", $"refs/heads/{ProjectIdGenerator.CONTEXT_BRANCH_PREFIX}"],
            cancellationToken: cancellationToken);
        return ctxRefs.IsSuccess && string.IsNullOrWhiteSpace(ctxRefs.StandardOutput);
    }

    private static async Task DeleteOrQuarantineDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await DeleteDirectoryForcefullyAsync(directoryPath, allowEmptyDirResidue: false, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            // Windows 杀软或索引器短暂占用句柄导致删除失败时，原子移至旁路目录让新裸仓立即重建。
            string quarantinePath = $"{directoryPath}.stale.{Guid.NewGuid():N}";
            Directory.Move(directoryPath, quarantinePath);
        }
    }

    private static async Task DeleteDirectoryForcefullyAsync(
        string directoryPath,
        bool allowEmptyDirResidue,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        for (int attempt = 0; attempt <= DeleteRetryDelaysMs.Length; attempt++)
        {
            ClearDirectoryReadOnlyAttributes(directoryPath);
            try
            {
                Directory.Delete(directoryPath, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!Directory.Exists(directoryPath))
                {
                    return;
                }

                // 若目录内文件已全部清空且调用方允许保留空目录（如 git worktree add 支持写入已有空目录），直接放行。
                if (allowEmptyDirResidue && !Directory.EnumerateFileSystemEntries(directoryPath).Any())
                {
                    return;
                }

                if (attempt == DeleteRetryDelaysMs.Length)
                {
                    throw;
                }

                await Task.Delay(DeleteRetryDelaysMs[attempt], cancellationToken);
            }
        }
    }

    private static void ClearDirectoryReadOnlyAttributes(string directoryPath)
    {
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        foreach (string dir in Directory.EnumerateDirectories(directoryPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(dir, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task SetBareHeadAsync(string targetRef, CancellationToken cancellationToken)
    {
        _ = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "symbolic-ref", "HEAD", targetRef],
            cancellationToken: cancellationToken);
    }

    private async Task<bool> CommitWorktreeIfChangedAsync(
        string worktreePath,
        string message,
        bool amendIfSingleRootCommit,
        CancellationToken cancellationToken)
    {
        GitCommandResult addRes = await _git.RunAsync(
            ["-C", worktreePath, "add", "-A"],
            cancellationToken: cancellationToken);
        addRes.EnsureSuccess("暂存工作树改动");

        GitCommandResult diffCached = await _git.RunAsync(
            ["-C", worktreePath, "diff", "--cached", "--quiet"],
            cancellationToken: cancellationToken);

        // diff --cached --quiet 退出码 0 代表无暂存改动。
        if (diffCached.ExitCode == 0)
        {
            return false;
        }

        bool shouldAmend = amendIfSingleRootCommit && await IsSingleEmptyRootCommitAsync(worktreePath, cancellationToken);

        List<string> commitArgs =
        [
            "-C",
            worktreePath,
            "-c",
            $"user.name={GetCommitterName()}",
            "-c",
            $"user.email={DEFAULT_COMMITTER_EMAIL}",
            "commit",
        ];

        if (shouldAmend)
        {
            commitArgs.Add("--amend");
        }

        commitArgs.Add("-m");
        commitArgs.Add(message);

        GitCommandResult commitRes = await _git.RunAsync(commitArgs, cancellationToken: cancellationToken);
        commitRes.EnsureSuccess("提交基准库工作树改动");
        return true;
    }

    private async Task<bool> IsSingleEmptyRootCommitAsync(string worktreePath, CancellationToken cancellationToken)
    {
        GitCommandResult countRes = await _git.RunAsync(
            ["-C", worktreePath, "rev-list", "--count", "HEAD"],
            cancellationToken: cancellationToken);
        if (!countRes.IsSuccess
            || !int.TryParse(countRes.StandardOutput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
            || count != 1)
        {
            return false;
        }

        GitCommandResult lsTree = await _git.RunAsync(
            ["-C", worktreePath, "ls-tree", "HEAD"],
            cancellationToken: cancellationToken);
        return lsTree.IsSuccess && string.IsNullOrWhiteSpace(lsTree.StandardOutput);
    }

    private async Task SaveRegistryAndCommitAsync(
        VaultRegistry registry,
        string commitMessage,
        bool pushMetaIfSynced,
        CancellationToken cancellationToken)
    {
        _ = registry.Deduplicate();
        await InverFileStore.WriteJsonAtomicAsync(Paths.RegistryFilePath, registry, cancellationToken);
        await CommitWorktreeIfChangedAsync(
            Paths.MetaWorktreePath,
            commitMessage,
            amendIfSingleRootCommit: false,
            cancellationToken: cancellationToken);

        if (pushMetaIfSynced && !IsLocalOnlyMode)
        {
            await PushMetaWithRetryUnlockedAsync(cancellationToken);
        }
    }

    private async Task PushMetaWithRetryUnlockedAsync(CancellationToken cancellationToken)
    {
        GitCommandResult firstAttempt = await RunPushBranchAsync(
            ProjectIdGenerator.META_BRANCH_NAME,
            networkTimeout: null,
            cancellationToken);
        if (firstAttempt.IsSuccess)
        {
            return;
        }

        // 并发写入窗口导致远端 meta 前进时，自动回拉自愈合并后重试推送一次。
        await TryFetchAndSyncMetaUnlockedAsync(networkTimeout: null, cancellationToken);
        GitCommandResult retryAttempt = await RunPushBranchAsync(
            ProjectIdGenerator.META_BRANCH_NAME,
            networkTimeout: null,
            cancellationToken);
        retryAttempt.EnsureSuccess($"推送基准库分支 {ProjectIdGenerator.META_BRANCH_NAME}");
    }

    private async Task<ContextGitState> InspectContextStateAsync(
        ManagedProjectEntry project,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        string localRef = $"refs/heads/{project.Branch}";
        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";

        // 单条 for-each-ref 一次查出本地与远端分支的存在性及 SHA，替代 4 次串行 git 调用。
        (string? localCommitSha, string? remoteCommitSha) = await ResolveTwoRefsAsync(localRef, remoteRef, cancellationToken);
        bool localBranchExists = localCommitSha is not null;
        bool remoteBranchExists = remoteCommitSha is not null;
        bool worktreeExists = Directory.Exists(worktreePath) && File.Exists(Path.Combine(worktreePath, ".git"));

        (int ahead, int behind) = await ComputeBranchDivergenceAsync(
            localBranchExists,
            remoteBranchExists,
            localRef,
            remoteRef,
            cancellationToken);

        bool hasLocalChanges = false;
        bool hasMergeConflict = false;
        ProjectManifest? manifest = null;

        if (worktreeExists)
        {
            GitCommandResult statusRes = await _git.RunAsync(
                ["-C", worktreePath, "status", "--porcelain=v1"],
                cancellationToken: cancellationToken);
            if (statusRes.IsSuccess && !string.IsNullOrWhiteSpace(statusRes.StandardOutput))
            {
                hasLocalChanges = true;
                hasMergeConflict = ContainsPorcelainConflictLine(statusRes.StandardOutput);
            }

            manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);

            // 远端分支存在本机尚未合并的新提交时，只读合并远端锚点与跨机同步告警，确保拉取前即可提前拦截漏推与回源告警。
            if (behind > 0 && remoteBranchExists)
            {
                ProjectManifest? remoteManifest = await TryReadManifestFromRefAsync(remoteRef, cancellationToken);
                if (remoteManifest is not null)
                {
                    manifest = MergeRemoteManifestSignals(manifest, remoteManifest, preferRemoteAnchor: !hasLocalChanges && ahead == 0);
                }
            }
        }
        else if (remoteBranchExists)
        {
            // 本机尚未检出工作树时，直接从远端分支对象中只读读取 manifest.json 以提前展示锚点与告警。
            manifest = await TryReadManifestFromRefAsync(remoteRef, cancellationToken);
        }

        return new ContextGitState
        {
            WorktreeExists = worktreeExists,
            BranchExists = localBranchExists,
            RemoteBranchExists = remoteBranchExists,
            Manifest = manifest,
            HasLocalChanges = hasLocalChanges,
            HasMergeConflict = hasMergeConflict,
            LocalCommitSha = localCommitSha,
            RemoteCommitSha = remoteCommitSha,
            AheadCount = ahead,
            BehindCount = behind,
        };
    }

    private async Task<(int Ahead, int Behind)> ComputeBranchDivergenceAsync(
        bool localBranchExists,
        bool remoteBranchExists,
        string localRef,
        string remoteRef,
        CancellationToken cancellationToken)
    {
        switch ((localBranchExists, remoteBranchExists))
        {
            case (true, true):
            {
                GitCommandResult countRes = await _git.RunAsync(
                    ["--git-dir", Paths.BareRepoPath, "rev-list", "--left-right", "--count", $"{localRef}...{remoteRef}"],
                    cancellationToken: cancellationToken);
                if (!countRes.IsSuccess || string.IsNullOrWhiteSpace(countRes.StandardOutput))
                {
                    return (0, 0);
                }

                string[] parts = countRes.StandardOutput.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    return (0, 0);
                }

                _ = int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ahead);
                _ = int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int behind);
                return (ahead, behind);
            }
            case (true, false):
                return IsLocalOnlyMode ? (0, 0) : (1, 0);
            case (false, true):
                return (0, 1);
            default:
                return (0, 0);
        }
    }

    private async Task<ProjectManifest?> TryReadManifestFromRefAsync(string gitRef, CancellationToken cancellationToken)
    {
        GitCommandResult showRes = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "show", $"{gitRef}:{ContextSpaceLayout.MANIFEST_FILE_NAME}"],
            cancellationToken: cancellationToken);
        if (!showRes.IsSuccess || string.IsNullOrWhiteSpace(showRes.StandardOutput))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ProjectManifest>(showRes.StandardOutput, InverJsonOptions.Default);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ProjectManifest MergeRemoteManifestSignals(
        ProjectManifest? localManifest,
        ProjectManifest remoteManifest,
        bool preferRemoteAnchor)
    {
        if (localManifest is null)
        {
            return remoteManifest;
        }

        Dictionary<string, SyncAlert> mergedAlerts = new(StringComparer.OrdinalIgnoreCase);
        foreach (SyncAlert alert in localManifest.SyncAlerts)
        {
            mergedAlerts[alert.Id] = alert;
        }

        foreach (SyncAlert remoteAlert in remoteManifest.SyncAlerts)
        {
            mergedAlerts[remoteAlert.Id] = remoteAlert;
        }

        return new ProjectManifest
        {
            SchemaVersion = localManifest.SchemaVersion,
            ProjectId = localManifest.ProjectId,
            RelPath = localManifest.RelPath,
            Anchor = preferRemoteAnchor && remoteManifest.Anchor is not null
                ? remoteManifest.Anchor
                : localManifest.Anchor,
            Phases = localManifest.Phases,
            Evidence = localManifest.Evidence,
            SyncAlerts = [.. mergedAlerts.Values],
        };
    }

    private Task TryFetchAndSyncMetaUnlockedAsync(CancellationToken cancellationToken) =>
        TryFetchAndSyncMetaUnlockedAsync(networkTimeout: null, cancellationToken);

    private async Task TryFetchAndSyncMetaUnlockedAsync(TimeSpan? networkTimeout, CancellationToken cancellationToken)
    {
        GitCommandResult fetchRes = await FetchBareOriginAsync(networkTimeout, cancellationToken);
        if (!fetchRes.IsSuccess)
        {
            return;
        }

        string remoteMetaRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{ProjectIdGenerator.META_BRANCH_NAME}";
        if (Directory.Exists(Paths.MetaWorktreePath) && await RefExistsAsync(remoteMetaRef, cancellationToken))
        {
            await SyncMetaBranchUnlockedAsync(cancellationToken);
        }
    }

    private async Task SyncMetaBranchUnlockedAsync(CancellationToken cancellationToken)
    {
        string remoteMetaRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{ProjectIdGenerator.META_BRANCH_NAME}";
        GitCommandResult ffResult = await _git.RunAsync(
            ["-C", Paths.MetaWorktreePath, "merge", "--ff-only", remoteMetaRef],
            cancellationToken: cancellationToken);
        if (ffResult.IsSuccess)
        {
            return;
        }

        // 多设备各自注册或迁移工程导致 meta 分叉时，先尝试普通三方合并，若冲突则按结构化语义自动自愈合并。
        VaultRegistry localRegistry = await LoadRegistryAsync(cancellationToken);
        ProjectRelocationHistory localRelocations = await LoadRelocationHistoryAsync(cancellationToken);
        VaultMeta localMeta = await LoadVaultMetaAsync(cancellationToken);

        GitCommandResult mergeResult = await _git.RunAsync(
            [
                "-C", Paths.MetaWorktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "merge", "--no-edit", remoteMetaRef,
            ],
            cancellationToken: cancellationToken);
        if (mergeResult.IsSuccess)
        {
            return;
        }

        VaultRegistry? remoteRegistry = await TryReadJsonFromRefAsync<VaultRegistry>(remoteMetaRef, "registry.json", cancellationToken);
        ProjectRelocationHistory? remoteRelocations = await TryReadJsonFromRefAsync<ProjectRelocationHistory>(remoteMetaRef, "relocations.json", cancellationToken);
        VaultMeta? remoteMeta = await TryReadJsonFromRefAsync<VaultMeta>(remoteMetaRef, "vault.meta.json", cancellationToken);

        IReadOnlyList<ProjectRelocationRecord> syntheticRelocations = [];
        if (remoteRegistry is not null)
        {
            VaultRegistryMergeResult mergedRegistry = VaultRegistry.MergeWithRelocations(localRegistry, remoteRegistry);
            syntheticRelocations = mergedRegistry.SyntheticRelocations;
            await InverFileStore.WriteJsonAtomicAsync(Paths.RegistryFilePath, mergedRegistry.Registry, cancellationToken);
        }

        if (remoteRelocations is not null
            || localRelocations.Entries.Count > 0
            || syntheticRelocations.Count > 0
            || File.Exists(Paths.RelocationsFilePath))
        {
            ProjectRelocationHistory mergedRelocations = ProjectRelocationHistory.Merge(
                localRelocations,
                remoteRelocations ?? new ProjectRelocationHistory(),
                syntheticRelocations);
            await InverFileStore.WriteJsonAtomicAsync(Paths.RelocationsFilePath, mergedRelocations, cancellationToken);
        }

        if (remoteMeta is not null)
        {
            VaultMeta mergedMeta = MergeVaultMeta(localMeta, remoteMeta);
            await InverFileStore.WriteJsonAtomicAsync(Paths.VaultMetaFilePath, mergedMeta, cancellationToken);
        }

        (await _git.RunAsync(["-C", Paths.MetaWorktreePath, "add", "-A"], cancellationToken: cancellationToken))
            .EnsureSuccess("暂存 meta 分支自动合并结果");
        (await _git.RunAsync(
            [
                "-C", Paths.MetaWorktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "commit", "--no-edit",
            ],
            cancellationToken: cancellationToken))
            .EnsureSuccess("提交 meta 注册表自动合并结果");
    }

    private async Task<T?> TryReadJsonFromRefAsync<T>(string gitRef, string fileName, CancellationToken cancellationToken)
    {
        GitCommandResult showRes = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "show", $"{gitRef}:{fileName}"],
            cancellationToken: cancellationToken);
        if (!showRes.IsSuccess || string.IsNullOrWhiteSpace(showRes.StandardOutput))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(showRes.StandardOutput, InverJsonOptions.Default);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static VaultMeta MergeVaultMeta(VaultMeta local, VaultMeta remote)
    {
        if (remote.EncryptionEnabled && !local.EncryptionEnabled)
        {
            return remote;
        }

        if (local.EncryptionEnabled && !remote.EncryptionEnabled)
        {
            return local;
        }

        return remote;
    }

    private async Task<(string? FirstSha, string? SecondSha)> ResolveTwoRefsAsync(
        string firstRef,
        string secondRef,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "for-each-ref", "--format=%(refname)%09%(objectname)", firstRef, secondRef],
            cancellationToken: cancellationToken);

        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return (null, null);
        }

        string? firstSha = null;
        string? secondSha = null;
        foreach (string rawLine in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.TrimEnd('\r');
            int tab = line.IndexOf('\t');
            if (tab <= 0 || tab + 1 >= line.Length)
            {
                continue;
            }

            string refName = line[..tab];
            string sha = line[(tab + 1)..].Trim();
            if (string.Equals(refName, firstRef, StringComparison.Ordinal))
            {
                firstSha = sha;
            }
            else if (string.Equals(refName, secondRef, StringComparison.Ordinal))
            {
                secondSha = sha;
            }
        }

        return (firstSha, secondSha);
    }

    private static bool ContainsPorcelainConflictLine(string porcelainOutput)
    {
        foreach (string rawLine in porcelainOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Length < 2)
            {
                continue;
            }

            char x = rawLine[0];
            char y = rawLine[1];
            if (x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D'))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> RefExistsAsync(string fullRefName, CancellationToken cancellationToken)
    {
        GitCommandResult result = await _git.RunAsync(
            ["--git-dir", Paths.BareRepoPath, "show-ref", "--verify", "--quiet", fullRefName],
            cancellationToken: cancellationToken);
        return result.IsSuccess;
    }

    private string GetCommitterName()
    {
        return string.IsNullOrWhiteSpace(_config.DeviceName) ? "Inver" : _config.DeviceName.Trim();
    }
}

/// <summary>
/// 基准远端工程注册表（<c>meta</c>）双向同步的结构化结果。
/// </summary>
public sealed class VaultMetaSyncResult
{
    /// <summary>
    /// 指示从基准远端拉取与自愈合并 <c>meta</c> 是否成功（纯本地模式同样返回 <c>true</c>）。
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// 指示因处于纯本地模式而跳过了远端同步。
    /// </summary>
    public bool SkippedLocalOnly { get; init; }

    /// <summary>
    /// 指示本地 <c>meta</c> 分支头部在本次同步中因远端新提交而发生了前进或合并更新。
    /// </summary>
    public bool MetaUpdatedFromRemote { get; init; }

    /// <summary>
    /// 指示本地领先远端的 <c>meta</c> 提交已成功补推至基准远端。
    /// </summary>
    public bool MetaPushedToRemote { get; init; }

    /// <summary>
    /// 指示拉取合并成功但本地领先 <c>meta</c> 的补推失败（不阻断本次读取）。
    /// </summary>
    public bool MetaPushFailed { get; init; }

    /// <summary>
    /// 拉取失败时的脱敏错误摘要。
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// 补推失败时的警告摘要。
    /// </summary>
    public string? PushWarningMessage { get; init; }
}

/// <summary>
/// 发起端执行受管工程跨目录迁移的结构化结果。
/// </summary>
public sealed class ProjectMoveOperationResult
{
    /// <summary>
    /// 指示工程迁移及元数据更新是否完整成功。
    /// </summary>
    public bool Succeeded { get; init; }

    /// <summary>
    /// 目标受管工程条目（成功时包含更新后的相对路径与修订号）。
    /// </summary>
    public ManagedProjectEntry Project { get; init; } = new();

    /// <summary>
    /// 迁移前的规范化相对路径。
    /// </summary>
    public string OldRelPath { get; init; } = string.Empty;

    /// <summary>
    /// 迁移后的规范化相对路径。
    /// </summary>
    public string NewRelPath { get; init; } = string.Empty;

    /// <summary>
    /// 底层目录移动与回滚执行详情（在前置校验拦截时为 <c>null</c>）。
    /// </summary>
    public DirectoryMoveResult? MoveResult { get; init; }

    /// <summary>
    /// 失败或取消时的说明文本。
    /// </summary>
    public string? ErrorMessage { get; init; }
}
