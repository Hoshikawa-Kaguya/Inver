using System.Text;
using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Paths;

namespace Inver.Core.Domain;

/// <summary>
/// 定义单个工程上下文的标准目录契约、骨架初始化与路径边界校验。
/// </summary>
public static class ContextSpaceLayout
{
    /// <summary>
    /// 工程清单文件名。
    /// </summary>
    public const string MANIFEST_FILE_NAME = "manifest.json";

    /// <summary>
    /// 低 Token 启动入口文件名。
    /// </summary>
    public const string STATE_FILE_NAME = "STATE.md";

    /// <summary>
    /// 工程上下文根目录的 Git 忽略文件名。
    /// </summary>
    public const string GITIGNORE_FILE_NAME = ".gitignore";

    /// <summary>
    /// 实施计划目录名。
    /// </summary>
    public const string PLANS_DIR_NAME = "plans";

    /// <summary>
    /// 调研与设计笔记目录名。
    /// </summary>
    public const string NOTES_DIR_NAME = "notes";

    /// <summary>
    /// 已完结阶段归档目录名。
    /// </summary>
    public const string ARCHIVE_DIR_NAME = "archive";

    /// <summary>
    /// 活跃证据目录名。
    /// </summary>
    public const string EVIDENCE_DIR_NAME = "evidence";

    /// <summary>
    /// 加密凭据密文目录名。
    /// </summary>
    public const string SECRETS_DIR_NAME = "secrets";

    /// <summary>
    /// 纯本地临时区目录名（永久不入库）。
    /// </summary>
    public const string SCRATCH_DIR_NAME = "scratch";

    /// <summary>
    /// 本机解密凭据隔离目录名（永久不入库）。
    /// </summary>
    public const string SECRETS_PLAIN_DIR_NAME = "secrets-plain";

    private const string GITKEEP_FILE_NAME = ".gitkeep";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] TrackedSubDirectories =
    [
        PLANS_DIR_NAME,
        NOTES_DIR_NAME,
        ARCHIVE_DIR_NAME,
        EVIDENCE_DIR_NAME,
        SECRETS_DIR_NAME,
    ];

    private static readonly string[] LocalOnlySubDirectories =
    [
        SCRATCH_DIR_NAME,
        SECRETS_PLAIN_DIR_NAME,
    ];

    private const string DEFAULT_GITIGNORE_CONTENT =
        "# 纯本地临时区与本机解密凭据目录永久不纳入版本同步\n" +
        "scratch/\n" +
        "secrets-plain/\n";

    /// <summary>
    /// 在指定工作树目录中幂等创建规范化的工程上下文骨架、忽略规则、入口文件与清单。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="manifest">初始工程清单对象。</param>
    /// <param name="displayName">工程展示名，用于填充默认入口模板。</param>
    /// <param name="initialStateMarkdown">可选自定义初始 <c>STATE.md</c> 内容。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task EnsureSkeletonAsync(
        string worktreePath,
        ProjectManifest manifest,
        string displayName,
        string? initialStateMarkdown = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Directory.CreateDirectory(worktreePath);

        foreach (string trackedDir in TrackedSubDirectories)
        {
            string fullDir = Path.Combine(worktreePath, trackedDir);
            Directory.CreateDirectory(fullDir);
            string gitkeepPath = Path.Combine(fullDir, GITKEEP_FILE_NAME);
            if (!File.Exists(gitkeepPath))
            {
                await File.WriteAllTextAsync(gitkeepPath, string.Empty, Utf8NoBom, cancellationToken);
            }
        }

        foreach (string localDir in LocalOnlySubDirectories)
        {
            Directory.CreateDirectory(Path.Combine(worktreePath, localDir));
        }

        string gitignorePath = Path.Combine(worktreePath, GITIGNORE_FILE_NAME);
        await File.WriteAllTextAsync(gitignorePath, DEFAULT_GITIGNORE_CONTENT, Utf8NoBom, cancellationToken);

        string statePath = Path.Combine(worktreePath, STATE_FILE_NAME);
        if (!File.Exists(statePath) || initialStateMarkdown is not null)
        {
            string content = initialStateMarkdown ?? BuildBlankStateMarkdown(displayName, manifest.RelPath);
            await File.WriteAllTextAsync(statePath, content, Utf8NoBom, cancellationToken);
        }

        await SaveManifestAsync(worktreePath, manifest, cancellationToken);
    }

    /// <summary>
    /// 从工程上下文根目录读取 <c>manifest.json</c>；不存在时返回 <c>null</c>。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>工程清单，或 <c>null</c>。</returns>
    public static async Task<ProjectManifest?> LoadManifestAsync(
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        string manifestPath = Path.Combine(worktreePath, MANIFEST_FILE_NAME);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        string json = await File.ReadAllTextAsync(manifestPath, Utf8NoBom, cancellationToken);
        return JsonSerializer.Deserialize<ProjectManifest>(json, InverJsonOptions.Default);
    }

    /// <summary>
    /// 将 <c>manifest.json</c> 原子写入工程上下文根目录。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="manifest">待写入清单。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task SaveManifestAsync(
        string worktreePath,
        ProjectManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Directory.CreateDirectory(worktreePath);

        string manifestPath = Path.Combine(worktreePath, MANIFEST_FILE_NAME);
        string tempPath = $"{manifestPath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(manifest, InverJsonOptions.Default) + "\n";

        try
        {
            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken);
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>
    /// 安全解析位于工程上下文内部的相对文件路径，阻止任何路径穿越行为。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="relativeFilePath">相对工程上下文根目录的路径。</param>
    /// <returns>受边界保护的本机绝对路径。</returns>
    public static string ResolveSafePath(string worktreePath, string relativeFilePath)
    {
        return RelativePathNormalizer.ResolveLocalPath(worktreePath, relativeFilePath);
    }

    private static string BuildBlankStateMarkdown(string displayName, string relPath)
    {
        string title = string.IsNullOrWhiteSpace(displayName) ? relPath : displayName;
        return
            $"# {title} — 工程状态入口\n\n" +
            $"- **工程路径**：`{relPath}`\n" +
            "- **当前阶段**：待补充\n\n" +
            "## 当前目标\n\n" +
            "- 待补充核心目标与范围\n\n" +
            "## 下一步行动\n\n" +
            "- [ ] 梳理当前代码状态并记录初始计划\n\n" +
            "## 关键阻塞与注意事项\n\n" +
            "- 暂无\n";
    }
}
