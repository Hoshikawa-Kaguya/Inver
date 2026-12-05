using System.Security.Cryptography;
using System.Text;
using Inver.Core.Domain;
using Inver.Core.Paths;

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

    /// <summary>
    /// 使用携带来源凭据名的已知凭据条目列表扫描单段文本内容。
    /// </summary>
    /// <param name="relativePath">文件相对路径。</param>
    /// <param name="content">待检查文本内容。</param>
    /// <param name="knownSecretEntries">带来源凭据逻辑名的已知明文值列表。</param>
    /// <returns>命中列表；已知凭据命中将携带 <see cref="SecretLeakFinding.SourceSecretName"/>。</returns>
    IReadOnlyList<SecretLeakFinding> ScanContent(
        string relativePath,
        string content,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries) =>
        ScanContent(relativePath, content, [.. knownSecretEntries.Select(e => e.Value)]);

    /// <summary>
    /// 使用携带来源凭据名的已知凭据条目列表流式扫描单个本机文本文件。
    /// </summary>
    /// <param name="fullFilePath">本机文件绝对路径。</param>
    /// <param name="relativePath">用于报告展示的相对路径。</param>
    /// <param name="knownSecretEntries">带来源凭据逻辑名的已知明文值列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>命中列表。</returns>
    Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
        string fullFilePath,
        string relativePath,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries,
        CancellationToken cancellationToken = default) =>
        ScanFileAsync(fullFilePath, relativePath, [.. knownSecretEntries.Select(e => e.Value)], cancellationToken);

    /// <summary>
    /// 使用携带来源凭据名的已知凭据条目列表扫描整个工程上下文工作树。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="knownSecretEntries">带来源凭据逻辑名的已知明文值列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>全部命中记录。</returns>
    Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
        string worktreePath,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries,
        CancellationToken cancellationToken = default) =>
        ScanWorktreeAsync(worktreePath, [.. knownSecretEntries.Select(e => e.Value)], cancellationToken);
}

/// <summary>
/// 带来源凭据逻辑名的已知明文值条目，仅在内存中瞬态用于防泄漏精确比对与来源归因。
/// </summary>
public sealed class KnownSecretEntry
{
    /// <summary>
    /// 来源加密凭据的逻辑名（如 <c>api.env</c> 或 <c>sankaku-credentials</c>）。
    /// </summary>
    public required string SecretName { get; init; }

    /// <summary>
    /// 提取出的待比对明文值（仅驻留内存，绝不落盘或打印）。
    /// </summary>
    public required string Value { get; init; }
}

/// <summary>
/// 供开发者交互确认是否纳入防泄漏监控的脱敏候选项（不含完整明文）。
/// </summary>
public sealed class SecretLeakCandidate
{
    /// <summary>
    /// 候选值所在文件的 1-based 行号。
    /// </summary>
    public int LineNumber { get; init; }

    /// <summary>
    /// 结构化文件（JSON / .env / YAML）中的键名；裸文本行则为 <c>null</c>。
    /// </summary>
    public string? KeyName { get; init; }

    /// <summary>
    /// 脱敏打码后的摘要预览（绝不暴露完整明文）。
    /// </summary>
    public required string MaskedPreview { get; init; }

    /// <summary>
    /// 候选值 UTF-8 字节的 SHA-256 小写十六进制指纹。
    /// </summary>
    public required string MatchSha256 { get; init; }

    /// <summary>
    /// 指示该候选值是否来自无键名裸文本行（单行或多行）。
    /// </summary>
    public bool IsBareLine { get; init; }
}

/// <summary>
/// 单条明文密钥疑似泄漏命中记录（仅保留打码片段与哈希指纹，绝不暴露完整明文）。
/// </summary>
public sealed class SecretLeakFinding
{
    /// <summary>
    /// 命中当前工程已知加密凭据明文的规则名称常量。
    /// </summary>
    public const string KNOWN_PROJECT_SECRET_RULE = "KnownProjectSecretMatch";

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

    /// <summary>
    /// 匹配片段 UTF-8 字节的 SHA-256 小写十六进制指纹，用于行号无关的泄漏豁免匹配。
    /// </summary>
    public string MatchSha256 { get; set; } = string.Empty;

    /// <summary>
    /// 当命中规则为 <see cref="KNOWN_PROJECT_SECRET_RULE"/> 时，指示来源托管加密凭据的逻辑名（不含明文）。
    /// </summary>
    public string? SourceSecretName { get; set; }

    /// <summary>
    /// 指示该命中是否精确匹配了本工程已登记的真实加密凭据值。
    /// </summary>
    public bool IsKnownProjectSecret =>
        string.Equals(RuleName, KNOWN_PROJECT_SECRET_RULE, StringComparison.Ordinal);
}

/// <summary>
/// 泄漏豁免指纹计算、匹配过滤与条目构造工具。
/// </summary>
public static class LeakExemptionMatcher
{
    /// <summary>
    /// 计算匹配片段的 SHA-256 小写十六进制指纹（仅用于豁免比对，绝不落盘明文）。
    /// </summary>
    /// <param name="matchedToken">原始匹配片段。</param>
    /// <returns>64 位小写十六进制哈希字符串。</returns>
    public static string ComputeMatchSha256(string matchedToken)
    {
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(matchedToken ?? string.Empty);
        try
        {
            Span<byte> hash = stackalloc byte[32];
            _ = SHA256.HashData(utf8Bytes, hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8Bytes);
        }
    }

    /// <summary>
    /// 判断单条命中记录是否已被指定豁免集合覆盖。
    /// </summary>
    /// <param name="finding">待判断的扫描命中记录。</param>
    /// <param name="exemptions">工程已批准的泄漏豁免列表。</param>
    /// <returns>若命中豁免则返回 <c>true</c>。</returns>
    public static bool IsExempted(
        SecretLeakFinding finding,
        IReadOnlyList<LeakExemptionEntry>? exemptions)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (exemptions is null || exemptions.Count == 0)
        {
            return false;
        }

        string findingPath = NormalizePathSafe(finding.RelativePath);
        foreach (LeakExemptionEntry entry in exemptions)
        {
            if (entry.Scope == LeakExemptionScope.KnownSecretValue)
            {
                if (finding.IsKnownProjectSecret
                    && !string.IsNullOrEmpty(finding.MatchSha256)
                    && string.Equals(finding.MatchSha256, entry.MatchSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            string entryPath = NormalizePathSafe(entry.RelativePath);
            if (!string.Equals(findingPath, entryPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.Scope == LeakExemptionScope.WholeFile)
            {
                // 整文件豁免仅放行常规正则误报；若文件内出现本工程真实已知加密凭据仍强制拦截。
                if (!finding.IsKnownProjectSecret)
                {
                    return true;
                }

                continue;
            }

            if (string.Equals(finding.RuleName, entry.RuleName, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(finding.MatchSha256)
                && string.Equals(finding.MatchSha256, entry.MatchSha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 过滤掉已被批准豁免的扫描命中，仅保留仍需拦截的记录。
    /// </summary>
    /// <param name="findings">原始扫描命中列表。</param>
    /// <param name="exemptions">已批准豁免列表。</param>
    /// <returns>未豁免的剩余命中列表。</returns>
    public static IReadOnlyList<SecretLeakFinding> FilterFindings(
        IReadOnlyList<SecretLeakFinding> findings,
        IReadOnlyList<LeakExemptionEntry>? exemptions)
    {
        if (findings.Count == 0 || exemptions is null || exemptions.Count == 0)
        {
            return findings;
        }

        List<SecretLeakFinding> remaining = new(findings.Count);
        foreach (SecretLeakFinding finding in findings)
        {
            if (!IsExempted(finding, exemptions))
            {
                remaining.Add(finding);
            }
        }

        return remaining;
    }

    /// <summary>
    /// 为单条命中构造指纹级泄漏豁免条目。
    /// </summary>
    /// <param name="finding">扫描命中记录。</param>
    /// <param name="deviceName">批准设备名。</param>
    /// <param name="reason">可选说明。</param>
    /// <returns>新建的豁免条目。</returns>
    public static LeakExemptionEntry CreateFindingExemption(
        SecretLeakFinding finding,
        string deviceName,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(finding);
        string normalizedPath = NormalizePathSafe(finding.RelativePath);
        string shortHash = finding.MatchSha256.Length >= 8
            ? finding.MatchSha256[..8]
            : Guid.NewGuid().ToString("N")[..8];

        return new LeakExemptionEntry
        {
            Id = $"ex-{shortHash}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}",
            Scope = LeakExemptionScope.Finding,
            RelativePath = normalizedPath,
            RuleName = finding.RuleName,
            MatchSha256 = finding.MatchSha256,
            MaskedPreview = finding.MaskedPreview,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            ApprovedByDeviceName = deviceName,
            ApprovedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// 为指定路径构造整文件级泄漏豁免条目。
    /// </summary>
    /// <param name="relativePath">相对路径。</param>
    /// <param name="deviceName">批准设备名。</param>
    /// <param name="reason">可选说明。</param>
    /// <returns>新建的整文件豁免条目。</returns>
    public static LeakExemptionEntry CreateWholeFileExemption(
        string relativePath,
        string deviceName,
        string? reason = null)
    {
        string normalizedPath = NormalizePathSafe(relativePath);
        string pathHash = ComputeMatchSha256(normalizedPath.ToLowerInvariant())[..8];

        return new LeakExemptionEntry
        {
            Id = $"ex-file-{pathHash}",
            Scope = LeakExemptionScope.WholeFile,
            RelativePath = normalizedPath,
            RuleName = null,
            MatchSha256 = null,
            MaskedPreview = null,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            ApprovedByDeviceName = deviceName,
            ApprovedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// 构造「已知凭据非敏感值忽略」豁免条目（例如裸凭据文件里被开发者确认仅为公开用户名的行），
    /// 生效后该值哈希不再在当前工程内触发 <see cref="SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE"/>。
    /// </summary>
    /// <param name="sourceSecretName">来源加密凭据的逻辑名。</param>
    /// <param name="matchSha256">忽略值的 SHA-256 小写十六进制指纹。</param>
    /// <param name="maskedPreview">脱敏预览片段。</param>
    /// <param name="deviceName">批准设备名。</param>
    /// <param name="reason">可选说明。</param>
    /// <returns>新建的凭据值忽略条目。</returns>
    public static LeakExemptionEntry CreateKnownSecretValueExemption(
        string sourceSecretName,
        string matchSha256,
        string maskedPreview,
        string deviceName,
        string? reason = null)
    {
        string normalizedSource = string.IsNullOrWhiteSpace(sourceSecretName)
            ? "*"
            : NormalizePathSafe(sourceSecretName);
        string shortHash = matchSha256.Length >= 8
            ? matchSha256[..8]
            : Guid.NewGuid().ToString("N")[..8];

        return new LeakExemptionEntry
        {
            Id = $"ex-val-{shortHash}",
            Scope = LeakExemptionScope.KnownSecretValue,
            RelativePath = normalizedSource,
            RuleName = SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
            MatchSha256 = matchSha256,
            MaskedPreview = maskedPreview,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            ApprovedByDeviceName = deviceName,
            ApprovedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// 将新豁免条目幂等并入清单（去重同路径/同粒度/同指纹）。
    /// </summary>
    /// <param name="exemptions">目标豁免集合。</param>
    /// <param name="entry">待加入的豁免条目。</param>
    /// <returns>若新增了条目返回 <c>true</c>，若已存在等价条目返回 <c>false</c>。</returns>
    public static bool AddOrUpdate(List<LeakExemptionEntry> exemptions, LeakExemptionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(exemptions);
        ArgumentNullException.ThrowIfNull(entry);

        string normalizedPath = string.Equals(entry.RelativePath, "*", StringComparison.Ordinal)
            ? "*"
            : NormalizePathSafe(entry.RelativePath);
        entry.RelativePath = normalizedPath;

        bool exists = exemptions.Any(existing =>
            existing.Scope == entry.Scope
            && (entry.Scope == LeakExemptionScope.KnownSecretValue
                ? string.Equals(existing.MatchSha256, entry.MatchSha256, StringComparison.OrdinalIgnoreCase)
                : string.Equals(NormalizePathSafe(existing.RelativePath), normalizedPath, StringComparison.OrdinalIgnoreCase)
                    && (entry.Scope == LeakExemptionScope.WholeFile
                        || (string.Equals(existing.RuleName, entry.RuleName, StringComparison.Ordinal)
                            && string.Equals(existing.MatchSha256, entry.MatchSha256, StringComparison.OrdinalIgnoreCase)))));
        if (exists)
        {
            return false;
        }

        exemptions.Add(entry);
        return true;
    }

    private static string NormalizePathSafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return RelativePathNormalizer.NormalizeRelativePath(path);
        }
        catch (ArgumentException)
        {
            return path.Trim().Replace('\\', '/');
        }
    }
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

    /// <summary>
    /// 读取本机已解密隔离区中带来源凭据逻辑名的已知明文凭据条目，供防泄漏扫描器精确归因来源凭据。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>带来源凭据名的已知明文条目列表。</returns>
    async Task<IReadOnlyList<KnownSecretEntry>> LoadKnownSecretEntriesAsync(
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> rawValues = await LoadKnownPlaintextValuesAsync(worktreePath, cancellationToken);
        return [.. rawValues.Select(v => new KnownSecretEntry { SecretName = string.Empty, Value = v })];
    }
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
