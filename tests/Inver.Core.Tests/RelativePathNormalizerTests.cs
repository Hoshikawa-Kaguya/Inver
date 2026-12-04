using Inver.Core.Paths;
using Xunit;

namespace Inver.Core.Tests;

public sealed class RelativePathNormalizerTests
{
    [Fact]
    public void NormalizeRelativePath_ConvertsBackslashesAndTrimsNoise()
    {
        string result = RelativePathNormalizer.NormalizeRelativePath(@"  .\Projects\\Tool\ProcMaid\  ");

        Assert.Equal("Projects/Tool/ProcMaid", result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("../Outside")]
    [InlineData("Projects/../../Outside")]
    [InlineData("/abs/unix/path")]
    [InlineData(@"C:\DEV\Projects\Demo")]
    public void NormalizeRelativePath_RejectsInvalidOrEscapingPaths(string rawPath)
    {
        Assert.Throws<ArgumentException>(() => RelativePathNormalizer.NormalizeRelativePath(rawPath));
    }

    [Fact]
    public void ToRelativePath_And_ResolveLocalPath_RoundTripInsideDevRoot()
    {
        string devRoot = Path.Combine(Path.GetTempPath(), "inver-norm-test-" + Guid.NewGuid().ToString("N"));
        string fullRepoPath = Path.Combine(devRoot, "Projects", "Tool", "Inver");

        string relative = RelativePathNormalizer.ToRelativePath(devRoot, fullRepoPath);
        string resolved = RelativePathNormalizer.ResolveLocalPath(devRoot, relative);

        Assert.Equal("Projects/Tool/Inver", relative);
        Assert.Equal(Path.GetFullPath(fullRepoPath), resolved, OperatingSystem.IsWindows());
    }

    [Fact]
    public void ToRelativePath_RejectsAbsolutePathOutsideDevRoot()
    {
        string devRoot = Path.Combine(Path.GetTempPath(), "inver-root-a");
        string outsidePath = Path.Combine(Path.GetTempPath(), "inver-root-b", "Demo");

        Assert.Throws<ArgumentException>(() => RelativePathNormalizer.ToRelativePath(devRoot, outsidePath));
    }

    [Fact]
    public void ToRelativePath_And_ResolveLocalPath_SupportDriveOrFilesystemRoot()
    {
        string driveRoot = OperatingSystem.IsWindows() ? @"C:\" : "/";
        string childPath = Path.Combine(driveRoot, "Projects", "Demo");

        string relative = RelativePathNormalizer.ToRelativePath(driveRoot, childPath);
        string resolved = RelativePathNormalizer.ResolveLocalPath(driveRoot, relative);

        Assert.Equal("Projects/Demo", relative);
        Assert.Equal(Path.GetFullPath(childPath), resolved, OperatingSystem.IsWindows());
    }

    [Fact]
    public void ProjectIdGenerator_IsDeterministicAcrossCasingAndProducesOrphanBranch()
    {
        string idLower = ProjectIdGenerator.Generate("projects/tool/procmaid");
        string idMixed = ProjectIdGenerator.Generate(@"Projects\Tool\ProcMaid");

        Assert.Equal(idLower, idMixed);
        Assert.StartsWith("procmaid-", idLower, StringComparison.Ordinal);
        Assert.Equal("ctx/" + idLower, ProjectIdGenerator.GetContextBranchName(idLower));
    }
}
