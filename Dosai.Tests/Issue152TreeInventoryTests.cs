using Depscan;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #152: one methods run walked the scan root 46 times, once per reader per search
///     pattern, and every walk paid the full directory listing again. The remembered walk
///     (<see cref="SafeFileRead.EnumerateTreeFiles" />) lists each (root, pattern) pair once per
///     command, and the answer is the real walk's, never a reimplementation of its matching:
///     exclusion scopes hold, and a command that rebuilds its fixture between two scans sees the
///     fresh tree because every command entry resets the memory.
/// </summary>
public class Issue152TreeInventoryTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue152-" + Guid.NewGuid().ToString("N"));

    public Issue152TreeInventoryTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(System.IO.Path.Combine(_root, "App.cs"), "class App { }\n");
        File.WriteAllText(System.IO.Path.Combine(_root, "Readme"), "no extension\n");
        Directory.CreateDirectory(System.IO.Path.Combine(_root, "lib"));
        File.WriteAllText(System.IO.Path.Combine(_root, "lib", "Helper.cs"), "class Helper { }\n");
        File.WriteAllText(System.IO.Path.Combine(_root, "lib", "Helper.csproj"), "<Project />");
    }

    public void Dispose()
    {
        SafeFileRead.ResetInventory();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void EnumerateTreeFiles_RemembersTheWalkForTheSameRootAndPattern()
    {
        SafeFileRead.ResetInventory();

        var first = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
        var second = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");

        // The remembered list is handed out as-is: one walk per (root, pattern) per command.
        Assert.Same(first, second);
        Assert.Equal(
            new[] { System.IO.Path.Combine(_root, "App.cs"), System.IO.Path.Combine(_root, "lib", "Helper.cs") },
            first);
    }

    [Fact]
    public void EnumerateTreeFiles_ADifferentPatternWalksItsOwnAnswer()
    {
        SafeFileRead.ResetInventory();

        var csFiles = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
        var projectFiles = SafeFileRead.EnumerateTreeFiles(_root, "*.csproj");

        Assert.NotSame(csFiles, projectFiles);
        Assert.Single(projectFiles);
    }

    [Fact]
    public void EnumerateTreeFiles_ReplaysTheWalksMessagesToLaterCallers()
    {
        SafeFileRead.ResetInventory();
        using var outside = new Issue150StreamAndDiscoveryTestsOutsideDir();
        var linked = System.IO.Path.Combine(_root, "Escape");
        try
        {
            File.CreateSymbolicLink(linked, outside.Path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            // Creating links needs privileges on some Windows hosts; the replay is covered
            // where links exist.
            return;
        }

        using var confinement = SafeFileRead.ConfineTo(_root);

        var firstReports = new List<string>();
        _ = SafeFileRead.EnumerateTreeFiles(_root, "*.*", firstReports.Add).ToList();
        var secondReports = new List<string>();
        _ = SafeFileRead.EnumerateTreeFiles(_root, "*.*", secondReports.Add).ToList();

        // The second caller of the pair reads the frozen list, and its diagnostics channel
        // still hears what its own walk would have reported: the confined-out link skip.
        Assert.Contains(firstReports, message => message.Contains("Escape", StringComparison.Ordinal));
        Assert.Equal(firstReports, secondReports);
    }

    private sealed class Issue150StreamAndDiscoveryTestsOutsideDir : IDisposable
    {
        public Issue150StreamAndDiscoveryTestsOutsideDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue152-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "outside.txt"), string.Empty);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void EnumerateTreeFiles_MatchesTheRealWalkForEveryPatternShape()
    {
        SafeFileRead.ResetInventory();

        foreach (var pattern in new[] { "*.*", "*.cs", "*.csproj", "App.cs", "no-such-name.txt" })
        {
            var remembered = SafeFileRead.EnumerateTreeFiles(_root, pattern);
            var direct = SafeFileRead.EnumerateAllFilesSafe(_root, pattern).ToList();
            Assert.Equal(direct, remembered);
        }

        // A root that does not exist yields nothing, both ways.
        Assert.Empty(SafeFileRead.EnumerateTreeFiles(System.IO.Path.Combine(_root, "missing"), "*.cs"));
        Assert.Empty(SafeFileRead.EnumerateAllFilesSafe(System.IO.Path.Combine(_root, "missing"), "*.cs").ToList());
    }

    [Fact]
    public void EnumerateTreeFiles_HoldsExclusionsLikeTheRealWalk()
    {
        SafeFileRead.ResetInventory();
        using var scope = PathExclusions.Apply(_root, ["lib"]);

        var remembered = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
        var direct = SafeFileRead.EnumerateAllFilesSafe(_root, "*.cs").ToList();

        Assert.Equal(direct, remembered);
        Assert.Equal(new[] { System.IO.Path.Combine(_root, "App.cs") }, remembered);
    }

    [Fact]
    public void ResetInventory_ACommandSeesAFreshlyRebuiltFixture()
    {
        SafeFileRead.ResetInventory();
        Assert.Single(SafeFileRead.EnumerateTreeFiles(_root, "*.csproj"));

        // A project appears between two scans (a build, a restore): a new command must see it,
        // which is why every command entry resets the memory.
        File.WriteAllText(System.IO.Path.Combine(_root, "lib", "Late.csproj"), "<Project />");
        Assert.Single(SafeFileRead.EnumerateTreeFiles(_root, "*.csproj"));

        SafeFileRead.ResetInventory();
        Assert.Equal(2, SafeFileRead.EnumerateTreeFiles(_root, "*.csproj").Count);
    }
}
