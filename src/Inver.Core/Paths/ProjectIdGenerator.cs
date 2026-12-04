using System.Security.Cryptography;
using System.Text;

namespace Inver.Core.Paths;

/// <summary>
/// 基于规范化工程相对路径生成跨设备一致的工程短 ID 与孤儿分支名。
/// </summary>
public static class ProjectIdGenerator
{
    /// <summary>
    /// 基准库全局元数据与默认主分支名。
    /// </summary>
    public const string META_BRANCH_NAME = "meta";

    /// <summary>
    /// 受管工程独立孤儿分支的固定前缀。
    /// </summary>
    public const string CONTEXT_BRANCH_PREFIX = "ctx/";

    private const int MAX_SLUG_LENGTH = 24;
    private const int HASH_HEX_LENGTH = 6;
    private const string FALLBACK_SLUG = "project";

    /// <summary>
    /// 根据规范化相对路径生成确定性且 Git 分支名安全的工程标识（格式：<c>{slug}-{hash6}</c>）。
    /// </summary>
    /// <param name="normalizedRelativePath">规范化后的 POSIX 相对路径。</param>
    /// <returns>稳定的受管工程 ID。</returns>
    public static string Generate(string normalizedRelativePath)
    {
        string cleanPath = RelativePathNormalizer.NormalizeRelativePath(normalizedRelativePath);
        string leafName = cleanPath.Split('/').Last();
        string slug = SanitizeSlug(leafName);

        // 统一转为小写再做摘要，保证 Windows 与大小写敏感平台下对同一路径生成稳定 ID。
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(cleanPath.ToLowerInvariant()));
        string hashHex = Convert.ToHexStringLower(hashBytes)[..HASH_HEX_LENGTH];
        return $"{slug}-{hashHex}";
    }

    /// <summary>
    /// 根据工程 ID 生成其在基准库中独占的孤儿分支名。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <returns>完整分支名，例如 <c>ctx/procmaid-a3f1c2</c>。</returns>
    public static string GetContextBranchName(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("受管工程 ID 不能为空。", nameof(projectId));
        }

        return CONTEXT_BRANCH_PREFIX + projectId.Trim();
    }

    private static string SanitizeSlug(string leafName)
    {
        StringBuilder builder = new(leafName.Length);
        bool previousDash = false;

        foreach (char ch in leafName.ToLowerInvariant())
        {
            bool isAsciiAlphaNum = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
            if (isAsciiAlphaNum)
            {
                builder.Append(ch);
                previousDash = false;
            }
            else if (!previousDash && builder.Length > 0)
            {
                builder.Append('-');
                previousDash = true;
            }

            if (builder.Length >= MAX_SLUG_LENGTH)
            {
                break;
            }
        }

        string trimmed = builder.ToString().Trim('-');
        return string.IsNullOrEmpty(trimmed) ? FALLBACK_SLUG : trimmed;
    }
}
