using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Inver.Core.Update;

/// <summary>
/// 表示遵循 SemVer 2.0.0 规范的语义版本号，支持解析、规范化与严格优先级比较。
/// </summary>
public sealed class SemVersion : IComparable<SemVersion>, IComparable, IEquatable<SemVersion>
{
    private readonly string[] _prereleaseIdentifiers;

    /// <summary>
    /// 使用主、次、修订号与可选预发布标识符初始化语义版本号。
    /// </summary>
    /// <param name="major">主版本号（非负整数）。</param>
    /// <param name="minor">次版本号（非负整数）。</param>
    /// <param name="patch">修订版本号（非负整数）。</param>
    /// <param name="prerelease">可选预发布标签（不含前导 <c>-</c>）。</param>
    public SemVersion(int major, int minor, int patch, string? prerelease = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);

        Major = major;
        Minor = minor;
        Patch = patch;

        if (string.IsNullOrWhiteSpace(prerelease))
        {
            Prerelease = null;
            _prereleaseIdentifiers = [];
            return;
        }

        string trimmed = prerelease.Trim();
        if (!TrySplitPrerelease(trimmed, out string[]? parts))
        {
            throw new ArgumentException($"无效的预发布版本标识符: {prerelease}", nameof(prerelease));
        }

        Prerelease = trimmed;
        _prereleaseIdentifiers = parts;
    }

    private SemVersion(int major, int minor, int patch, string? prerelease, string[] prereleaseIdentifiers)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
        _prereleaseIdentifiers = prereleaseIdentifiers;
    }

    /// <summary>
    /// 主版本号。
    /// </summary>
    public int Major { get; }

    /// <summary>
    /// 次版本号。
    /// </summary>
    public int Minor { get; }

    /// <summary>
    /// 修订版本号。
    /// </summary>
    public int Patch { get; }

    /// <summary>
    /// 可选预发布标签（如 <c>rc.1</c>）；稳定版为 <c>null</c>。
    /// </summary>
    public string? Prerelease { get; }

    /// <summary>
    /// 指示当前版本是否为预发布版本。
    /// </summary>
    public bool IsPrerelease => Prerelease is not null;

    /// <summary>
    /// 不含 <c>v</c> 前缀与构建元数据的规范化版本号（如 <c>0.1.0</c> 或 <c>0.2.0-rc.1</c>）。
    /// </summary>
    public string Normalized => IsPrerelease
        ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{Prerelease}")
        : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    /// <summary>
    /// 对应的 Git / Release 标签名（如 <c>v0.1.0</c>）。
    /// </summary>
    public string TagName => "v" + Normalized;

    /// <summary>
    /// 尝试解析版本字符串（允许可选 <c>v</c>/<c>V</c> 前缀与 <c>+</c> 构建元数据）。
    /// </summary>
    /// <param name="raw">原始版本字符串。</param>
    /// <param name="version">解析成功时的语义版本对象。</param>
    /// <returns>解析成功返回 <c>true</c>，否则返回 <c>false</c>。</returns>
    public static bool TryParse(string? raw, [NotNullWhen(true)] out SemVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        int plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            ReadOnlySpan<char> buildMeta = span[(plusIndex + 1)..];
            if (buildMeta.IsEmpty)
            {
                return false;
            }

            span = span[..plusIndex];
        }

        ReadOnlySpan<char> corePart = span;
        string? prereleaseText = null;
        string[] prereleaseParts = [];

        int dashIndex = span.IndexOf('-');
        if (dashIndex >= 0)
        {
            corePart = span[..dashIndex];
            string rawPrerelease = span[(dashIndex + 1)..].ToString();
            if (!TrySplitPrerelease(rawPrerelease, out string[]? parsedParts))
            {
                return false;
            }

            prereleaseText = rawPrerelease;
            prereleaseParts = parsedParts;
        }

        string[] coreSegments = corePart.ToString().Split('.');
        if (coreSegments.Length != 3)
        {
            return false;
        }

        if (!TryParseNonNegativeCorePart(coreSegments[0], out int major)
            || !TryParseNonNegativeCorePart(coreSegments[1], out int minor)
            || !TryParseNonNegativeCorePart(coreSegments[2], out int patch))
        {
            return false;
        }

        version = new SemVersion(major, minor, patch, prereleaseText, prereleaseParts);
        return true;
    }

    /// <summary>
    /// 解析版本字符串；格式不合法时抛出 <see cref="FormatException"/>。
    /// </summary>
    /// <param name="raw">原始版本字符串。</param>
    /// <returns>解析后的语义版本对象。</returns>
    public static SemVersion Parse(string raw)
    {
        if (!TryParse(raw, out SemVersion? parsed))
        {
            throw new FormatException($"无法解析语义版本号: {raw}");
        }

        return parsed;
    }

    /// <summary>
    /// 判断当前目标版本相对于基准版本是否属于跨主版本升级。
    /// </summary>
    /// <param name="current">当前已安装版本。</param>
    /// <returns>主版本号严格升高时返回 <c>true</c>。</returns>
    public bool IsMajorUpgradeFrom(SemVersion current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return Major > current.Major;
    }

    /// <summary>
    /// 判断当前目标版本相对于基准版本是否属于降级回滚。
    /// </summary>
    /// <param name="current">当前已安装版本。</param>
    /// <returns>目标版本严格低于当前版本时返回 <c>true</c>。</returns>
    public bool IsDowngradeFrom(SemVersion current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return CompareTo(current) < 0;
    }

    /// <inheritdoc />
    public int CompareTo(SemVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        if (!IsPrerelease && !other.IsPrerelease)
        {
            return 0;
        }

        if (!IsPrerelease)
        {
            return 1;
        }

        if (!other.IsPrerelease)
        {
            return -1;
        }

        int minCount = Math.Min(_prereleaseIdentifiers.Length, other._prereleaseIdentifiers.Length);
        for (int index = 0; index < minCount; index++)
        {
            int partCmp = ComparePrereleaseIdentifier(
                _prereleaseIdentifiers[index],
                other._prereleaseIdentifiers[index]);
            if (partCmp != 0)
            {
                return partCmp;
            }
        }

        return _prereleaseIdentifiers.Length.CompareTo(other._prereleaseIdentifiers.Length);
    }

    /// <inheritdoc />
    public int CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        if (obj is SemVersion other)
        {
            return CompareTo(other);
        }

        throw new ArgumentException($"对象类型必须为 {nameof(SemVersion)}。", nameof(obj));
    }

    /// <inheritdoc />
    public bool Equals(SemVersion? other) =>
        other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) =>
        obj is SemVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(Major, Minor, Patch, Prerelease ?? string.Empty);

    /// <inheritdoc />
    public override string ToString() => Normalized;

    /// <summary>
    /// 比较两个语义版本是否等价。
    /// </summary>
    public static bool operator ==(SemVersion? left, SemVersion? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right));

    /// <summary>
    /// 比较两个语义版本是否不等价。
    /// </summary>
    public static bool operator !=(SemVersion? left, SemVersion? right) =>
        !(left == right);

    /// <summary>
    /// 判断左操作数是否严格低于右操作数。
    /// </summary>
    public static bool operator <(SemVersion? left, SemVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    /// <summary>
    /// 判断左操作数是否不高于右操作数。
    /// </summary>
    public static bool operator <=(SemVersion? left, SemVersion? right) =>
        left is null || left.CompareTo(right) <= 0;

    /// <summary>
    /// 判断左操作数是否严格高于右操作数。
    /// </summary>
    public static bool operator >(SemVersion? left, SemVersion? right) =>
        left is not null && left.CompareTo(right) > 0;

    /// <summary>
    /// 判断左操作数是否不低于右操作数。
    /// </summary>
    public static bool operator >=(SemVersion? left, SemVersion? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    private static bool TryParseNonNegativeCorePart(string rawSegment, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(rawSegment))
        {
            return false;
        }

        if (rawSegment.Length > 1 && rawSegment[0] == '0')
        {
            return false;
        }

        foreach (char ch in rawSegment)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(rawSegment, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TrySplitPrerelease(string rawPrerelease, [NotNullWhen(true)] out string[]? identifiers)
    {
        identifiers = null;
        if (string.IsNullOrEmpty(rawPrerelease))
        {
            return false;
        }

        string[] parts = rawPrerelease.Split('.');
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part))
            {
                return false;
            }

            bool allDigits = true;
            foreach (char ch in part)
            {
                bool isDigit = ch is >= '0' and <= '9';
                bool isValid = isDigit || (ch is >= 'A' and <= 'Z') || (ch is >= 'a' and <= 'z') || ch == '-';
                if (!isValid)
                {
                    return false;
                }

                if (!isDigit)
                {
                    allDigits = false;
                }
            }

            if (allDigits && part.Length > 1 && part[0] == '0')
            {
                return false;
            }
        }

        identifiers = parts;
        return true;
    }

    private static int ComparePrereleaseIdentifier(string left, string right)
    {
        bool leftNumeric = IsAsciiDigitsOnly(left);
        bool rightNumeric = IsAsciiDigitsOnly(right);

        if (leftNumeric && rightNumeric)
        {
            if (left.Length != right.Length)
            {
                return left.Length.CompareTo(right.Length);
            }

            return string.CompareOrdinal(left, right);
        }

        if (leftNumeric)
        {
            return -1;
        }

        if (rightNumeric)
        {
            return 1;
        }

        return string.CompareOrdinal(left, right);
    }

    private static bool IsAsciiDigitsOnly(string value)
    {
        foreach (char ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}
