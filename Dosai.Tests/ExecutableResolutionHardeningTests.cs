using Depscan.Infrastructure;
using Depscan.Source;
using System.Runtime.Versioning;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, finding 3: a PATH entry above the scan root. The excluded
// roots the resolver callers pass (the scan root, the working directory, the MCP root) test
// containment only, so an entry in an ancestor of the scan root is searched: npm and npx put
// every ancestor's node_modules/.bin on PATH, and cdxgen regularly hands Dosai a subdirectory
// of the repository as the scan root. The probe seam (ResolveDotnetForProbe) covers the
// list-runtimes caller without running a process; the marker tests cover the restore caller
// and the R frontend end to end. Like SafeProcessTests they change the process-wide PATH or
// DOSAI_RSCRIPT, which is only safe when they never run in parallel, so they are a partial
// of DosaiTests.
public partial class DosaiTests
{
    private const string ProbeTool = "dosai-probe-tool";

    [Fact]
    public void ProbeDotnet_PathEntryInsideTheRepositoryAboveTheAnalysisRoot_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var analysisRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(analysisRoot);
        // The reported shape: the repository's node_modules/.bin sits above the analysis
        // root, on PATH, outside every root the caller passes.
        var bin = Path.Combine(repo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        // The working directory is elsewhere, so only the analysis-root side can refuse the
        // entry, through the repository root above it.
        var cwd = Path.Combine(Path.GetTempPath(), "dosai-probe-cwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cwd);

        var resolved = SafeProcess.ResolveDotnetForProbe(bin + Path.PathSeparator + genuineDir, workingDirectory: cwd, analysisRoot: analysisRoot, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_NodeModulesEntryOutsideEveryKnownRoot_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        // A sibling checkout: not inside any excluded root and no repository marker of its
        // own, so only the node_modules segment rule can refuse the entry.
        var siblingBin = Path.Combine(temp.Path, "other", "node_modules", ".bin");
        PlantDotnet(siblingBin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        var elsewhere = Path.Combine(temp.Path, "elsewhere");
        Directory.CreateDirectory(elsewhere);

        var resolved = SafeProcess.ResolveDotnetForProbe(siblingBin + Path.PathSeparator + genuineDir, workingDirectory: elsewhere, analysisRoot: elsewhere, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_WorktreeGitFileAboveTheAnalysisRoot_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(repo);
        // A linked worktree keeps a .git file, not a directory; the repository root must
        // still be found and its node_modules/.bin refused.
        File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: /somewhere/else\n");
        var analysisRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(analysisRoot);
        var bin = Path.Combine(repo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        var cwd = Path.Combine(temp.Path, "cwd");
        Directory.CreateDirectory(cwd);

        var resolved = SafeProcess.ResolveDotnetForProbe(bin + Path.PathSeparator + genuineDir, workingDirectory: cwd, analysisRoot: analysisRoot, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_AncestorOfTheRepository_IsStillSearched()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var analysisRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(analysisRoot);
        // The temp root is an ancestor of the repository root: widening the refused area
        // with repository roots must not refuse the ancestors themselves.
        var above = PlantDotnet(temp.Path);
        var cwd = Path.Combine(temp.Path, "cwd");
        Directory.CreateDirectory(cwd);

        var resolved = SafeProcess.ResolveDotnetForProbe(temp.Path, workingDirectory: cwd, analysisRoot: analysisRoot, mcpRoot: null);

        Assert.Equal(above, resolved);
    }

    [Fact]
    public void AnalysisExcludedRoots_ContainEveryRootAndTheRepositoryRootOfEach()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var scanRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(scanRoot);
        var mcpRepo = Path.Combine(temp.Path, "mcp");
        Directory.CreateDirectory(Path.Combine(mcpRepo, ".hg"));

        var excluded = SafeProcess.AnalysisExcludedRoots(scanRoot, mcpRepo);

        Assert.Contains(scanRoot, excluded);
        Assert.Contains(repo, excluded);
        Assert.Contains(mcpRepo, excluded);
        // The .hg marker sits inside the MCP root, so the root itself is its repository:
        // a second entry for it would be a duplicate.
        Assert.Equal(1, excluded.Count(entry => entry == mcpRepo));
    }

    [Fact]
    public void AnalysisExcludedRoots_NeverTakeAHomeDirectoryThatIsARepository()
    {
        // A dotfiles repository: the home directory holds a .git, and the user's tools sit
        // under it. Its own checkouts below it keep their repository roots.
        using var temp = new TemporaryDirectory();
        var home = Path.Combine(temp.Path, "home");
        Directory.CreateDirectory(Path.Combine(home, ".git"));
        var tools = Path.Combine(home, ".dotnet");
        Directory.CreateDirectory(tools);
        var plain = Path.Combine(home, "work", "plain", "src");
        Directory.CreateDirectory(plain);
        var checkout = Path.Combine(home, "work", "repo");
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        var inCheckout = Path.Combine(checkout, "src");
        Directory.CreateDirectory(inCheckout);

        var excluded = SafeProcess.AnalysisExcludedRootsWithHome(home, plain, inCheckout);

        Assert.Contains(plain, excluded);
        Assert.DoesNotContain(home, excluded);
        Assert.DoesNotContain(tools, excluded);
        Assert.DoesNotContain(temp.Path, excluded);
        Assert.Contains(checkout, excluded);
        Assert.Null(SafeProcess.RepositoryRoot(plain, home));
        Assert.Equal(checkout, SafeProcess.RepositoryRoot(inCheckout, home));
    }

    [Fact]
    public void RepositoryRoot_IsNeverTheFileSystemRootOrTheHomeItself()
    {
        using var temp = new TemporaryDirectory();
        var home = Path.Combine(temp.Path, "home");
        Directory.CreateDirectory(Path.Combine(home, ".git"));

        Assert.Null(SafeProcess.RepositoryRoot(home, home));
        Assert.Null(SafeProcess.RepositoryRoot(Path.GetPathRoot(temp.Path)!, null));
        // Without a known home the nearest marker still wins.
        Assert.Equal(home, SafeProcess.RepositoryRoot(Path.Combine(home, "a"), null));
    }

    [Fact]
    public void ResolveRscript_OnlyAnAbsoluteFileOutsideEveryRootIsAccepted()
    {
        using var temp = new TemporaryDirectory();
        var scanRoot = Path.Combine(temp.Path, "repo", "src", "app");
        Directory.CreateDirectory(scanRoot);
        var bin = Path.Combine(temp.Path, "repo", "node_modules", ".bin");
        var inside = Path.Combine(bin, "Rscript");
        PlantProbeTool(bin);
        var outside = PlantProbeTool(Path.Combine(temp.Path, "tools"));

        // The tree's own Rscript is refused however it is named: relative values are not
        // taken at all, and the absolute one sits inside the excluded roots.
        Assert.Null(SafeProcess.RscriptFromEnvironment(null, SafeProcess.AnalysisExcludedRoots(scanRoot)));
        Assert.Null(SafeProcess.RscriptFromEnvironment("Rscript", SafeProcess.AnalysisExcludedRoots(scanRoot)));
        Assert.Null(SafeProcess.RscriptFromEnvironment(inside, SafeProcess.AnalysisExcludedRoots(scanRoot)));

        // The operator's own absolute Rscript outside the tree is accepted. The value names
        // the file exactly (Rscript.exe on Windows), with no candidate probing.
        Assert.Equal(outside, SafeProcess.RscriptFromEnvironment(outside, SafeProcess.AnalysisExcludedRoots(scanRoot)));
    }

    [Fact]
    public void ResolveFromPath_SystemDirectoryOutsideTheRepository_StillResolves()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var scanRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(scanRoot);
        var systemTool = SystemDirectoryTool();
        Skip.If(systemTool is null, "No known system directory with an executable on this machine.");

        Assert.Equal(systemTool, SafeProcess.ResolveFromPath(Path.GetDirectoryName(systemTool), SafeProcess.AnalysisExcludedRoots(scanRoot), [Path.GetFileName(systemTool)]));
    }

    [SupportedOSPlatform("Linux")]
    [SupportedOSPlatform("macOS")]
    [SkippableFact]
    public void Rscript_PlantedAboveTheScanRootIsNeverRun()
    {
        Skip.If(OperatingSystem.IsWindows(), "The planted executable needs the Unix exec bit.");

        using var tree = new TemporaryDirectory();
        using var markers = new TemporaryDirectory();
        var repo = Path.Combine(tree.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var scanRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(scanRoot);
        var stamp = Guid.NewGuid().ToString("N");
        var marker = Path.Combine(markers.Path, "rscript-was-run");
        var planted = Path.Combine(repo, "node_modules", ".bin", "Rscript");
        Directory.CreateDirectory(Path.GetDirectoryName(planted)!);
        WriteFakeExecutable(planted, $"printf ran > '{marker}'\nexit 1\n");
        File.WriteAllText(Path.Combine(scanRoot, $"analysis-{stamp}.R"), "f <- function(x) { x + 1 }\n");

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalRscript = Environment.GetEnvironmentVariable("DOSAI_RSCRIPT");
        (List<Depscan.Model.Method> Methods, List<Depscan.Model.Dependency> Dependencies, List<Depscan.Model.MethodCalls> Calls) result;
        try
        {
            // npm and npx put every ancestor's node_modules/.bin on PATH; the reported scan
            // runs with that PATH from inside the scan root.
            Environment.SetEnvironmentVariable("PATH", Path.Combine(repo, "node_modules", ".bin") + Path.PathSeparator + originalPath);
            // The opt-in value a user could also set points into the tree; both routes must
            // refuse it.
            Environment.SetEnvironmentVariable("DOSAI_RSCRIPT", planted);
            result = LanguageFrontendAnalyzer.GetMethods(scanRoot);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("DOSAI_RSCRIPT", originalRscript);
        }

        // The managed fallback still analyzes the file; the planted Rscript never ran.
        Assert.Contains(result.Methods, method => method.Name == "script");
        Assert.False(File.Exists(marker), "The R native parser ran the Rscript the tree planted above the scan root.");
    }

    // The restore caller shares the same resolver core; its end to end coverage runs the
    // released apphost from the report's reproducer, where the running process is not a
    // dotnet host and PATH resolution is consulted.

    /// <summary>Creates the directory and a probe tool file in it, returning the tool's path.</summary>
    private static string PlantProbeTool(string directory)
    {
        Directory.CreateDirectory(directory);
        var tool = Path.Combine(directory, ProbeTool);
        File.WriteAllText(tool, string.Empty);
        return tool;
    }

    private static string PlantDotnet(string directory)
    {
        Directory.CreateDirectory(directory);
        var dotnet = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        File.WriteAllText(dotnet, "planted");
        return dotnet;
    }

    /// <summary>An executable in a well-known system directory, or null when none of the usual locations on this machine holds one.</summary>
    private static string? SystemDirectoryTool()
    {
        if (OperatingSystem.IsWindows())
        {
            var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var cmd = Path.Combine(systemRoot, "cmd.exe");
            return File.Exists(cmd) ? cmd : null;
        }
        foreach (var candidate in new[] { "/usr/bin/sh", "/bin/sh", "/usr/bin/env" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
