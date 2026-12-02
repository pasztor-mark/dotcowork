using Dwa.Protocol.Fold;

namespace Dwa.Tests;

public class PathPatternTests
{
    [Fact]
    public void Normalize_WindowsSeparators()
    {
        Assert.Equal("src/a.ts", PathPattern.Normalize(@"C:\repo\src\a.ts", @"C:\repo", true));
        Assert.Equal("src/a.ts", PathPattern.Normalize(@"c:\REPO\src\a.ts", @"C:\repo\", true));
        Assert.Equal("src/a.ts", PathPattern.Normalize(@".\src\a.ts", @"C:\repo", true));
    }

    [Fact]
    public void Normalize_PosixAbsoluteAndRelative()
    {
        Assert.Equal("src/a.ts", PathPattern.Normalize("/repo/src/a.ts", "/repo", false));
        Assert.Equal("src/a.ts", PathPattern.Normalize("./src//a.ts", "/repo", false));
        Assert.Null(PathPattern.Normalize("/repo2/a.ts", "/repo", false));
        Assert.Null(PathPattern.Normalize("/other/a.ts", "/repo", false));
    }

    [Fact]
    public void Normalize_RejectsEscape()
    {
        Assert.Null(PathPattern.Normalize("../x", "/repo", false));
        Assert.Null(PathPattern.Normalize("src/../../x", "/repo", false));
    }

    [Theory]
    [InlineData("src/**", "src/a.ts", true)]
    [InlineData("src/**", "src/a/b/c.ts", true)]
    [InlineData("src/**", "src", true)]
    [InlineData("src/**/x.ts", "src/x.ts", true)]
    [InlineData("src/**/x.ts", "src/a/b/x.ts", true)]
    [InlineData("src/**", "docs/a.ts", false)]
    public void Matches_DoubleStar(string pattern, string path, bool expected) =>
        Assert.Equal(expected, PathPattern.Matches(pattern, path));

    [Theory]
    [InlineData("src/*.ts", "src/a.ts", true)]
    [InlineData("src/*.ts", "src/a/b.ts", false)]
    [InlineData("src/*", "src/a/b", false)]
    [InlineData("a*c", "abbc", true)]
    [InlineData("a*c", "abbd", false)]
    public void Matches_SingleStarStaysInSegment(string pattern, string path, bool expected) =>
        Assert.Equal(expected, PathPattern.Matches(pattern, path));

    [Theory]
    [InlineData("src/**", "src/api/*", true)]
    [InlineData("src/api/*", "src/**", true)]
    [InlineData("src/**", "docs/*", false)]
    [InlineData("src/a.ts", "src/a.ts", true)]
    [InlineData("src/a.ts", "src/b.ts", false)]
    [InlineData("src/**", "src/a.ts", true)]
    [InlineData("src/a.ts", "src/*.ts", true)]
    [InlineData("src/*.ts", "docs/a.ts", false)]
    public void Overlaps_PrefixRule(string a, string b, bool expected) =>
        Assert.Equal(expected, PathPattern.Overlaps(a, b));

    [Fact]
    public void Matches_PathologicalDoubleStars_FinishQuickly()
    {
        var pattern = string.Concat(Enumerable.Repeat("**/a/", 30)) + "b";
        var path = string.Join('/', Enumerable.Repeat("a", 60));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(PathPattern.Matches(pattern, path));
        Assert.False(PathPattern.Overlaps(pattern, path));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));
    }
}
