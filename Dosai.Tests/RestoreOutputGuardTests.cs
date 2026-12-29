using Xunit;

namespace Depscan.Tests;

public class RestoreOutputGuardTests
{
    // Which project.assets.json files belong to a scan root is decided in RestoreOutputFiles
    // alone, so a file the caller names with --restore-output reaches every reader. This test
    // fails when another line of Dosai/ spells the file name as a whole string, which a second
    // listing or probe of the files needs.
    private static readonly (string File, string Marker)[] Allowlist =
    [
        ("Dosai/References/RestoreOutputFiles.cs", "private const string FileName"),
        // The source label of a resolution fact.
        ("Dosai/References/PackageUrlResolver.cs", "AddPackage(tables, parts[0], parts[1], \"project.assets.json\""),
    ];

    [Fact]
    public void RestoreOutput_IsListedInOnePlace()
    {
        var projectDirectory = DosaiSourceDirectory();
        var violations = Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file =>
            {
                var relative = Path.GetRelativePath(Path.GetDirectoryName(projectDirectory)!, file).Replace('\\', '/');
                return File.ReadAllLines(file)
                    .Select(line => line.Trim())
                    .Where(line => !line.StartsWith("//", StringComparison.Ordinal))
                    .Where(line => line.Contains("assets.json\"", StringComparison.Ordinal))
                    .Where(line => !Allowlist.Any(entry => entry.File == relative && line.Contains(entry.Marker, StringComparison.Ordinal)))
                    .Select(line => $"{relative}: {line}");
            })
            .ToList();

        Assert.Empty(violations);
    }

    private static string DosaiSourceDirectory()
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
