using Depscan;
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
    public void ResolveFromPath_SystemDirectoryOutsideTheRepository_StillResolves()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var scanRoot = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(scanRoot);
        var systemTool = SystemDirectoryTool();
        Skip.If(systemTool is null, "No known system directory with an executable on this machine.");

        Assert.Equal(systemTool, SafeProcess.ResolveFromPath(Path.GetDirectoryName(systemTool), [scanRoot], [Path.GetFileName(systemTool)]));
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
        (List<Depscan.Method> Methods, List<Depscan.Dependency> Dependencies, List<Depscan.MethodCalls> Calls) result;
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
