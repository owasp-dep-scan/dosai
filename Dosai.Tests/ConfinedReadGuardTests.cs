using Xunit;

namespace Depscan.Tests;

public class ConfinedReadGuardTests
{
    // Every read of a scanned tree goes through SafeFileRead's confined open: a value read
    // twice by path can race with a link planted between the check and the read, and a FIFO
    // or a device named like a source file must not block or flood the scan. This test fails
    // when a raw read of a tree path appears in Dosai/ outside the allowlist below. The
    // allowlist holds the reads that are not tree content: the implementation itself, the
    // machine locations (reference packs, shared frameworks, the NuGet cache, the user's own
    // NuGet.Config), the JSON output files the process writes, and the two guarded fallbacks
    // named in their comments.
    private static readonly (string File, string Marker, string Reason)[] Allowlist =
    [
        ("Dosai/Infrastructure/SafeFileRead.cs", "", "the confined open itself owns the raw handles"),
        ("Dosai/References/FrameworkPackageOverrides.cs", "", "the reference pack's data/PackageOverrides.txt: machine content by construction"),
        ("Dosai/References/FrameworkReferences.cs", "", "reference packs, shared frameworks and the NuGet cache: machine content by construction, read while the MCP server is confined"),
        ("Dosai/References/CompilationReferenceSet.cs", "Origin.Framework => new FileStream", "framework-pack files are machine content"),
        ("Dosai/DataFlow/DataFlowAssembly.cs", "new FileStream(local, FileMode.Open", "the pack or shared-framework copy FindInstalledAssembly named: machine content, the tree copy is confined above it"),
        ("Dosai/CommandLine.cs", "new FileStream(outputFile, FileMode.Create", "the JSON output file this process writes"),
        ("Dosai/DataFlow/DataFlow.cs", "new FileStream(outputFile, FileMode.Create", "the JSON output file this process writes"),
        ("Dosai/Dosai.cs", "new FileStream(outputFile, FileMode.Create", "the JSON output file this process writes"),
        ("Dosai/Dosai.cs", "Directory.GetDirectories(frameworkRoot)", "the machine's shared-framework directories"),
        ("Dosai/Dosai.cs", "FileVersionInfo.GetVersionInfo", "no handle form; the read is skipped while a confinement scope is active, see the comment there"),
        ("Dosai/References/NuGetRestoreCache.cs", "XDocument.Load(configFile)", "the user-level NuGet.Config in the user profile: machine configuration"),
        ("Dosai/References/PackageUrlResolver.cs", "XDocument.Load(stream)", "the stream is SafeFileRead.OpenRead's confined handle on the project file"),
    ];

    private const string BannedMarkers = """
        File.ReadAllText(
        File.ReadAllLines(
        File.ReadAllBytes(
        File.ReadLines(
        File.OpenText(
        File.OpenHandle(
        File.OpenRead(
        File.Open(
        new FileStream(
        new StreamReader(
        XDocument.Load(
        XmlReader.Create(
        MetadataReference.CreateFromFile(
        FileVersionInfo.GetVersionInfo(
        ZipFile.OpenRead(
        Directory.GetFiles(
        Directory.EnumerateFiles(
        Directory.GetDirectories(
        Directory.EnumerateDirectories(
        """;

    [Fact]
    public void TreeReads_GoThroughTheConfinedOpen()
    {
        var projectDirectory = FindProjectDirectory();
        var violations = new List<string>();
        foreach (var sourceFile in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Path.GetDirectoryName(projectDirectory)!, sourceFile).Replace('\\', '/');
            foreach (var line in CommentFreeLines(sourceFile))
            {
                foreach (var marker in BannedMarkers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!line.Contains(marker, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (Allowlist.Any(entry => entry.File == relative
                        && (entry.Marker.Length == 0 || line.Contains(entry.Marker, StringComparison.Ordinal))))
                    {
                        continue;
                    }
                    violations.Add($"{relative}: {line.Trim()}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "a raw read of a tree path appeared outside the confined open and its allowlist:\n" + string.Join("\n", violations));
    }

    /// <summary>Source lines with comments removed, so a marker named in prose does not match.</summary>
    private static IEnumerable<string> CommentFreeLines(string sourceFile)
    {
        foreach (var line in File.ReadAllLines(sourceFile))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }
            yield return trimmed;
        }
    }

    /// <summary>The Dosai/ project directory, walking up from the test's own location.</summary>
    private static string FindProjectDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Dosai", "Dosai.csproj")))
        {
            current = current.Parent;
        }
        Assert.NotNull(current);
        return Path.Combine(current!.FullName, "Dosai");
    }
}
