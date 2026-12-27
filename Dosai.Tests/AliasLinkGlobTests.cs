using System.Diagnostics;
using Depscan;
using Depscan.Projects;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     The <c>&lt;Compile Include&gt;</c> matcher of the alias plans: a pattern is tree content,
///     so repeated <c>**</c> segments must not make the match exponential, and segments compare
///     as the platform's file system does.
/// </summary>
public class AliasLinkGlobTests
{
    [Theory]
    [InlineData("/r/Shared/*.cs", "/r/Shared/Guard.cs", true)]
    [InlineData("/r/Shared/*.cs", "/r/Shared/Sub/Guard.cs", false)]
    [InlineData("/r/**/*.cs", "/r/Guard.cs", true)]
    [InlineData("/r/**/*.cs", "/r/a/b/c/Guard.cs", true)]
    [InlineData("/r/**/**/b/**/G?ard.cs", "/r/a/b/Guard.cs", true)]
    [InlineData("/r/**/b/*.cs", "/r/a/c/Guard.cs", false)]
    [InlineData("/r/Shared/Guard.cs", "/r/Shared/Guard.cs", true)]
    [InlineData("/r/Shared/Guard.cs", "/r/Shared/Guard.csx", false)]
    public void MatchesLink_FollowsMsBuildGlobs(string pattern, string candidate, bool expected) =>
        Assert.Equal(expected, AliasCompilations.MatchesLink(pattern, candidate));

    [Fact]
    public void MatchesLink_ComparesSegmentsAsTheFileSystemDoes()
    {
        var ignoresCase = !OperatingSystem.IsLinux();
        Assert.Equal(ignoresCase, AliasCompilations.MatchesLink("/r/shared/*.CS", "/r/Shared/Guard.cs"));
        Assert.Equal(ignoresCase, AliasCompilations.MatchesLink("/r/SHARED/guard.cs", "/r/Shared/Guard.cs"));
    }

    [Fact]
    public void MatchesLink_RepeatedGlobstarsStayFast()
    {
        var pattern = "/r/" + string.Concat(Enumerable.Repeat("**/", 30)) + "nomatch.cs";
        var candidate = "/r/" + string.Join('/', Enumerable.Range(0, 40).Select(index => "d" + index)) + "/Guard.cs";
        var watch = Stopwatch.StartNew();

        Assert.False(AliasCompilations.MatchesLink(pattern, candidate));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"matching took {watch.Elapsed}");
    }
}
