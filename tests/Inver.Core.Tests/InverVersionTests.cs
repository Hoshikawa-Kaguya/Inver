using Inver.Core;
using Xunit;

namespace Inver.Core.Tests;

public sealed class InverVersionTests
{
    [Fact]
    public void Current_ResolvesNonEmptyAssemblyVersion()
    {
        Assert.False(string.IsNullOrWhiteSpace(InverVersion.Current));
        Assert.NotEqual("0.0.0", InverVersion.Current);
        Assert.Equal(InverVersion.Resolve(typeof(InverVersion).Assembly), InverVersion.Current);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("0.2.0-rc.1", "0.2.0-rc.1")]
    [InlineData("1.2.3+deadbeef", "1.2.3")]
    [InlineData("1.2.3-beta.2+20261208.1", "1.2.3-beta.2")]
    [InlineData("  2.0.0-alpha.1 +sha1234  ", "2.0.0-alpha.1")]
    public void TryNormalizeInformationalVersion_ValidInput_StripsBuildMetadataOnly(
        string raw,
        string expected)
    {
        bool parsed = InverVersion.TryNormalizeInformationalVersion(raw, out string? normalized);

        Assert.True(parsed);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+buildonly")]
    [InlineData("   +buildonly")]
    public void TryNormalizeInformationalVersion_EmptyOrMetadataOnly_ReturnsFalse(string? raw)
    {
        bool parsed = InverVersion.TryNormalizeInformationalVersion(raw, out string? normalized);

        Assert.False(parsed);
        Assert.Null(normalized);
    }

    [Fact]
    public void Resolve_NullAssembly_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => InverVersion.Resolve(null!)); // SAFE: 故意传入空值验证参数守卫。
    }
}
