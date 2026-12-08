using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Inver.Core;

/// <summary>
/// 提供 Inver 全局唯一版本号的运行时读取入口，统一派生自解决方案构建配置中的程序集版本元数据。
/// </summary>
public static class InverVersion
{
    private const string FALLBACK_VERSION = "0.0.0";

    /// <summary>
    /// 当前运行程序集的规范化语义版本号（保留预发布标签，不含 <c>+</c> 构建元数据）。
    /// </summary>
    public static string Current { get; } = Resolve(typeof(InverVersion).Assembly);

    /// <summary>
    /// 从指定程序集元数据解析规范化语义版本号。
    /// 优先读取 <see cref="AssemblyInformationalVersionAttribute"/>，缺失时回退至程序集三位版本号，均不可用时返回 <c>0.0.0</c>。
    /// </summary>
    /// <param name="assembly">目标程序集。</param>
    /// <returns>规范化版本号字符串。</returns>
    public static string Resolve(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        AssemblyInformationalVersionAttribute? infoAttr =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (TryNormalizeInformationalVersion(infoAttr?.InformationalVersion, out string? normalized))
        {
            return normalized;
        }

        Version? version = assembly.GetName().Version;
        if (version is null)
        {
            return FALLBACK_VERSION;
        }

        return version.Build >= 0 ? version.ToString(3) : version.ToString(2);
    }

    internal static bool TryNormalizeInformationalVersion(
        string? rawInformationalVersion,
        [NotNullWhen(true)] out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(rawInformationalVersion))
        {
            normalized = null;
            return false;
        }

        ReadOnlySpan<char> span = rawInformationalVersion.AsSpan().Trim();
        int plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            span = span[..plusIndex].TrimEnd();
        }

        if (span.IsEmpty)
        {
            normalized = null;
            return false;
        }

        normalized = span.Length == rawInformationalVersion.Length
            ? rawInformationalVersion
            : span.ToString();
        return true;
    }
}
