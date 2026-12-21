using Xunit;

namespace Depscan.Tests;

internal static class DosaiSourceTree
{
    public static string ProjectDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Dosai", "Dosai.csproj")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return Path.Combine(current!.FullName, "Dosai");
    }

    public static IEnumerable<(string RelativePath, string Line)> CodeLines()
    {
        var projectDirectory = ProjectDirectory();
        foreach (var sourceFile in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Path.GetDirectoryName(projectDirectory)!, sourceFile).Replace('\\', '/');
            foreach (var line in File.ReadAllLines(sourceFile))
            {
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    yield return (relative, trimmed);
                }
            }
        }
    }
}
