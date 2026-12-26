using Depscan;
using Depscan.Crypto;
using Depscan.Infrastructure;
using Dosai.Tests;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Review of issues #150, #152 and #153: how often a command lists the scan root, that a
///     node_modules link cannot hide the tree's own project, and the memo and debug counters
///     that sit beside the remembered walks. These tests read per-process walk counters and the
///     shared inventory, so they run alone.
/// </summary>
[Collection(WallClockCollection.Name)]
public class WalkCountTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-walks-" + Guid.NewGuid().ToString("N"));

    public WalkCountTests() => Directory.CreateDirectory(_root);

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

    private string Write(string relative, string content)
    {
        var path = System.IO.Path.Combine(_root, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private const string AppProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n";

    private static bool TryLinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private void WriteNodeModulesStore(int packages)
    {
        for (var i = 0; i < packages; i++)
        {
            Write(System.IO.Path.Combine("node_modules", "p" + i, "lib", "f.js"), "x\n");
            Write(System.IO.Path.Combine("node_modules", "p" + i, "lib", "Planted" + i + ".cs"), "class Planted" + i + " { }\n");
        }
    }

    [Fact]
    public void Methods_WorkspaceLinkIntoNodeModules_KeepsTheTreesOwnProject()
    {
        // npm, yarn and pnpm create node_modules/<pkg> -> ../packages/<pkg> for a workspace
        // package. node_modules sorts before packages, so a walk that followed the link first
        // marked the project visited and then skipped packages/api itself.
        Write("package.json", "{ \"workspaces\": [\"packages/*\"] }\n");
        Write(System.IO.Path.Combine("packages", "api", "Api.csproj"), AppProject);
        Write(System.IO.Path.Combine("packages", "api", "Program.cs"), "class Program { static void Main() { System.Console.WriteLine(\"x\"); } }\n");
        Directory.CreateDirectory(System.IO.Path.Combine(_root, "node_modules"));
        if (!TryLinkDirectory(System.IO.Path.Combine(_root, "node_modules", "api"), System.IO.Path.Combine(_root, "packages", "api")))
        {
            return;
        }
        SafeFileRead.ResetInventory();

        var files = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
        var result = Depscan.Dosai.GetMethodsSlice(_root);

        Assert.Equal(new[] { System.IO.Path.Combine(_root, "packages", "api", "Program.cs") }, files);
        Assert.Contains(result.Methods!, method => method.Name == "Main");
        Assert.All(result.MethodCalls ?? [], call => Assert.Equal("packages/api/Program.cs", call.Path));
        Assert.NotEmpty(result.MethodCalls ?? []);
    }

    [Fact]
    public void EnumerateAllFilesSafe_PrunesNodeModulesBelowTheRootOnly()
    {
        Write("App.cs", "class App { }\n");
        Write(System.IO.Path.Combine("sub", "Node_Modules", "pkg", "Hidden.cs"), "class Hidden { }\n");
        Write(System.IO.Path.Combine("node_modules", "pkg", "Hidden.cs"), "class Hidden2 { }\n");

        Assert.Equal(new[] { System.IO.Path.Combine(_root, "App.cs") }, SafeFileRead.EnumerateAllFilesSafe(_root, "*.cs").ToList());

        // A scan root inside node_modules keeps working (the #145 property).
        var inside = System.IO.Path.Combine(_root, "node_modules", "pkg");
        Assert.Equal(new[] { System.IO.Path.Combine(inside, "Hidden.cs") }, SafeFileRead.EnumerateAllFilesSafe(inside, "*.cs").ToList());
    }

    [Fact]
    public void Methods_ListsEachRootAndPatternOnce_AndSkipsTheNodeModulesStore()
    {
        Write("App.csproj", AppProject);
        Write("Program.cs", "System.Console.WriteLine(\"hello\");\n");
        WriteNodeModulesStore(40);
        // A build of the tree beside its source: an assembly outside every package folder makes
        // the classifier ask about the root's content, and a walk that answer may start must
        // share the remembered (root, "*.*") pair rather than add one of its own.
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_root, "bin", "Release", "net11.0"));
        EmitFixture.EmitApplication(System.IO.Path.Combine(_root, "bin", "Release", "net11.0", "App.dll"), "App",
            (System.IO.Path.Combine(_root, "Program.cs"), "System.Console.WriteLine(\"hello\");\n"));
        SafeFileRead.ResetInventory();
        var before = SafeFileRead.WalkCountFor(_root);

        _ = Depscan.Dosai.GetMethodsSlice(_root);
        var methodsWalks = SafeFileRead.WalkCountFor(_root) - before;

        // 14 walks before FrameworkContext listed the tree through the remembered walk too;
        // 13 distinct root and pattern pairs is the budget.
        Assert.InRange(methodsWalks, 1, 13);
        Assert.DoesNotContain(SafeFileRead.EnumerateTreeFiles(_root, "*.*"), file => file.Contains("node_modules", StringComparison.Ordinal));
    }

    [Fact]
    public void Crypto_NestedAnalysesShareTheRemembered_Walks()
    {
        Write("App.csproj", AppProject);
        Write("Program.cs", "System.Console.WriteLine(\"hello\");\n");
        SafeFileRead.ResetInventory();
        var beforeMethods = SafeFileRead.WalkCountFor(_root);
        _ = Depscan.Dosai.GetMethodsSlice(_root);
        var methodsWalks = SafeFileRead.WalkCountFor(_root) - beforeMethods;

        SafeFileRead.ResetInventory();
        var beforeCrypto = SafeFileRead.WalkCountFor(_root);
        _ = CryptoAnalyzer.Analyze(_root);
        var cryptoWalks = SafeFileRead.WalkCountFor(_root) - beforeCrypto;

        // Crypto runs the methods and data-flow analyses of the same tree; each nested entry
        // used to clear the remembered walks and list the tree again (27 walks against 14).
        Assert.True(cryptoWalks <= methodsWalks + 2, $"crypto listed the tree {cryptoWalks} times, methods {methodsWalks}");
    }

    [Fact]
    public void InventoryScope_OnlyTheOutermostEntryForgetsTheWalks()
    {
        Write("App.cs", "class App { }\n");
        IReadOnlyList<string> outerList;
        using (SafeFileRead.BeginInventoryScope())
        {
            outerList = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
            using (SafeFileRead.BeginInventoryScope())
            {
                Assert.Same(outerList, SafeFileRead.EnumerateTreeFiles(_root, "*.cs"));
            }
            Assert.Same(outerList, SafeFileRead.EnumerateTreeFiles(_root, "*.cs"));
        }

        using (SafeFileRead.BeginInventoryScope())
        {
            Assert.NotSame(outerList, SafeFileRead.EnumerateTreeFiles(_root, "*.cs"));
        }
    }

    [Fact]
    public void EnumerateTreeFiles_ATrailingSeparatorSharesTheWalk()
    {
        Write("App.cs", "class App { }\n");
        SafeFileRead.ResetInventory();
        var before = SafeFileRead.WalkCountFor(_root);

        var plain = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
        var withSeparator = SafeFileRead.EnumerateTreeFiles(_root + System.IO.Path.DirectorySeparatorChar, "*.cs");

        Assert.Same(plain, withSeparator);
        Assert.Equal(1, SafeFileRead.WalkCountFor(_root) - before);
    }

    [Fact]
    public void OutsideRootMemoFor_IsOneMemoPerRootUntilTheInventoryResets()
    {
        SafeFileRead.ResetInventory();
        var first = SafeFileRead.OutsideRootMemoFor(_root);
        var second = SafeFileRead.OutsideRootMemoFor(_root + System.IO.Path.DirectorySeparatorChar);

        Assert.Same(first, second);
        Assert.False(first.IsOutside(System.IO.Path.Combine(_root, "a.cs")));

        SafeFileRead.ResetInventory();
        Assert.NotSame(first, SafeFileRead.OutsideRootMemoFor(_root));
    }

    [Fact]
    public void HasDirectorySegmentBelowRoot_ADirectoryNamedWithLeadingDotsIsBelowTheRoot()
    {
        var file = System.IO.Path.Combine(_root, "..cache", "node_modules", "pkg", "Npm.cs");

        Assert.True(PathSegments.IsUnderNodeModules(_root, file));
        Assert.True(PathSegments.HasDirectorySegmentBelowRoot(_root, System.IO.Path.Combine(_root, "..cache", "bin", "A.cs"), "bin"));
        // A path that really leaves the root is still outside it.
        Assert.False(PathSegments.IsUnderNodeModules(_root, System.IO.Path.Combine(_root, "..", "other", "node_modules", "pkg", "Npm.cs")));
    }

    [Fact]
    public void Methods_DotDotDirectoryHoldingNodeModules_IsSkipped()
    {
        Write(System.IO.Path.Combine("App", "App.csproj"), AppProject);
        Write(System.IO.Path.Combine("App", "Program.cs"), "class Program { static void Main() { System.Console.WriteLine(\"x\"); } }\n");
        Write(System.IO.Path.Combine("..cache", "node_modules", "pkg", "Npm.cs"), "class Npm { public void Run() { } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(_root);

        Assert.DoesNotContain(result.Methods!, method => method.ClassName == "Npm");
        Assert.Contains(result.Methods!, method => method.Name == "Main");
    }

    [Fact]
    public void RememberedWalk_ReplaysTheExcludedCountsToLaterReaders()
    {
        Write("App.cs", "class App { }\n");
        Write(System.IO.Path.Combine("skip", "A.cs"), "class A { }\n");
        Write(System.IO.Path.Combine("skip2", "B.cs"), "class B { }\n");
        DebugLog.Configure(true);
        try
        {
            SafeFileRead.ResetInventory();
            using var scope = PathExclusions.Apply(_root, ["skip", "skip2"]);

            var beforeFirst = DebugLog.ExcludedTotals;
            _ = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
            var firstDelta = DebugLog.ExcludedTotals.Directories - beforeFirst.Directories;
            var beforeSecond = DebugLog.ExcludedTotals;
            _ = SafeFileRead.EnumerateTreeFiles(_root, "*.cs");
            var secondDelta = DebugLog.ExcludedTotals.Directories - beforeSecond.Directories;

            Assert.Equal(2, firstDelta);
            Assert.Equal(firstDelta, secondDelta);
        }
        finally
        {
            DebugLog.Configure(false);
        }
    }
}
