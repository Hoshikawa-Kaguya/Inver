namespace Inver.Core.Security;

/// <summary>
/// 明文凭据防泄漏扫描器契约，用于在文档写入与推送前拦截明文密钥。
/// </summary>
public interface ISecretLeakScanner
{
    /// <summary>
    /// 扫描单段文本内容是否包含已知凭据字面值或常见高危密钥模式。
    /// </summary>
    /// <param name="relativePath">文件相对路径（仅用于定位报告）。</param>
    /// <param name="content">待检查文本内容。</param>
    /// <param name="knownSecretValues">可选的当前工程已知明文凭据值列表。</param>
    /// <returns>命中列表；空列表表示安全通过。</returns>
    IReadOnlyList<SecretLeakFinding> ScanContent(
        string relativePath,
        string content,
        IReadOnlyList<string>? knownSecretValues = null);

    /// <summary>
    /// 流式扫描单个本机文本文件是否包含已知凭据或高危密钥模式（跳过二进制与超大文件）。
    /// </summary>
    /// <param name="fullFilePath">本机文件绝对路径。</param>
    /// <param name="relativePath">用于报告展示的相对路径。</param>
    /// <param name="knownSecretValues">可选的已知明文凭据值列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>命中列表；空列表表示安全通过。</returns>
    Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
        string fullFilePath,
        string relativePath,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 扫描工程上下文工作树中的全部可同步文本区域（排除密文目录与本机临时目录）。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="knownSecretValues">可选的已知明文凭据值列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>全部命中记录。</returns>
    Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
        string worktreePath,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 单条明文密钥疑似泄漏命中记录（仅保留打码片段，绝不暴露完整明文）。
/// </summary>
public sealed class SecretLeakFinding
{
    /// <summary>
    /// 命中文件相对工程上下文根目录的路径。
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 命中的 1-based 行号。
    /// </summary>
    public int LineNumber { get; set; }

    /// <summary>
    /// 触发告警的规则名称（例如已知凭据精确匹配或具体密钥模式名）。
    /// </summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>
    /// 脱敏打码后的摘要片段，便于人工定位而不泄露原值。
    /// </summary>
    public string MaskedPreview { get; set; } = string.Empty;
}

/// <summary>
/// 同步引擎在拉取或推送阶段与加密凭据子系统的解耦回调契约。
/// </summary>
public interface IProjectSecretSyncHook
{
    /// <summary>
    /// 在拉取完成后，按当前基准库解锁状态将密文凭据静默解密至本机隔离区。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解密同步结果说明（包含已解密数或未解锁提示）。</returns>
    Task<SecretSyncHookResult> MaterializeSecretsAsync(
        string worktreePath,
        string projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取本机已解密隔离区中已知明文凭据的值，供防泄漏扫描器做精确字面比对。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已知明文凭据字符串列表。</returns>
    Task<IReadOnlyList<string>> LoadKnownPlaintextValuesAsync(
        string worktreePath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 同步阶段加密凭据解密回调的执行结果。
/// </summary>
public sealed class SecretSyncHookResult
{
    /// <summary>
    /// 是否执行了本机明文解密（无密文或密钥未解锁时为 <c>false</c>）。
    /// </summary>
    public bool Executed { get; set; }

    /// <summary>
    /// 存在密文但因主密钥尚未解锁而跳过解密。
    /// </summary>
    public bool Locked { get; set; }

    /// <summary>
    /// 本次写入本机隔离区的凭据文件数。
    /// </summary>
    public int MaterializedCount { get; set; }

    /// <summary>
    /// 可选的人类可读提示信息。
    /// </summary>
    public string? Message { get; set; }
}
