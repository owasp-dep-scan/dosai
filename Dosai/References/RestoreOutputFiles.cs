using System.Text.Json;
using Depscan.Infrastructure;
using Depscan.Projects;

namespace Depscan.References;

/// <summary>
///     One <c>project.assets.json</c> of a scan root. <paramref name="NamedProjectFile" /> is set
///     for a file the caller named: the project file of the tree that it was restored for, spelled
///     as the tree walk spells it. A file the walk found has null.
/// </summary>
internal sealed record RestoreOutputFile(string Path, string? NamedProjectFile = null)
{
    public bool IsNamed => NamedProjectFile is not null;
}

/// <summary>
///     The one place that says which restore output belongs to a scan root: the
///     <c>project.assets.json</c> files of the tree, and the ones the caller names with
///     <c>--restore-output</c> because the build writes them outside the tree (an artifacts layout,
///     a redirected obj folder). A named file is accepted only when the project it records is a
///     project file of the scanned tree, and nothing else beside it is read. Which package folders
///     its entries may point to is decided exactly as for a file of the tree.
/// </summary>
internal static class RestoreOutputFiles
{
    private const string FileName = "project.assets.json";

    private static readonly string[] ProjectFilePatterns = ["*.csproj", "*.vbproj", "*.fsproj"];

    private static readonly AsyncLocal<Selection?> Current = new();

    /// <summary>
    ///     Names restore output files for the scans started on this execution context until the
    ///     returned scope is disposed. A relative path is relative to the working directory.
    /// </summary>
    public static IDisposable Apply(IEnumerable<string>? files)
    {
        var previous = Current.Value;
        var named = (files ?? [])
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .Select(FullPathOrAsWritten)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Current.Value = named.Length > 0 ? new Selection(named) : null;
        return new Scope(previous);
    }

    /// <summary>
    ///     The key of a per-root cache whose value depends on restore output: the root itself when
    ///     no file is named.
    /// </summary>
    public static string CacheKey(string root) =>
        Current.Value is { } selection ? root + "\u0000" + string.Join("\u0000", selection.Files) : root;

    /// <summary>
    ///     The restore output of <paramref name="root" />: the accepted named files first, so they
    ///     answer before a leftover file of the same project in the tree, then the files of the
    ///     tree in the order of the walk. A named file the walk finds too is listed once, as a
    ///     file of the tree. An npm package's restore output is not the tree's (issue #153).
    /// </summary>
    public static IReadOnlyList<RestoreOutputFile> ForRoot(string root)
    {
        var treeFiles = TreeFiles(root);
        var found = treeFiles.Select(file => new RestoreOutputFile(file)).ToList();
        return Current.Value is { } selection ? [.. selection.For(root, treeFiles).Accepted, .. found] : found;
    }

    /// <summary>One line for each named file that <paramref name="root" /> does not take, saying why.</summary>
    public static IReadOnlyList<string> SkippedDiagnostics(string root) =>
        Current.Value is { } selection ? selection.For(root, TreeFiles(root)).Skipped : [];

    /// <summary>
    ///     Whether the project has restore output: the default <c>obj/project.assets.json</c>
    ///     beside it, or a named file that records it.
    /// </summary>
    public static bool ExistsFor(string root, string projectFile)
    {
        var fullProjectFile = System.IO.Path.GetFullPath(projectFile);
        return File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fullProjectFile)!, "obj", FileName))
               || Current.Value is not null && ForRoot(root).Any(file => file.NamedProjectFile is { } named
                   && SafeFileRead.PathComparer.Equals(System.IO.Path.GetFullPath(named), fullProjectFile));
    }

    private static List<string> TreeFiles(string root) =>
        SafeFileRead.EnumerateTreeFiles(root, FileName)
            .Where(file => !PathSegments.IsUnderNodeModules(root, file))
            .ToList();

    private static string FullPathOrAsWritten(string file)
    {
        try
        {
            return System.IO.Path.GetFullPath(file);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return file;
        }
    }

    private sealed record Resolution(List<RestoreOutputFile> Accepted, List<string> Skipped);

    /// <summary>The named files of one command, judged once per scan root.</summary>
    private sealed class Selection(string[] files)
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Resolution> _byRoot =
            new(StringComparer.Ordinal);

        public string[] Files { get; } = files;

        public Resolution For(string root, List<string> treeFiles) =>
            _byRoot.GetOrAdd(root, static (key, state) => Resolve(key, state.Files, state.TreeFiles),
                (Files, TreeFiles: treeFiles));
    }

    private static Resolution Resolve(string root, string[] named, List<string> treeFiles)
    {
        var resolution = new Resolution([], []);
        var taken = new HashSet<string>(treeFiles.Select(Physical), SafeFileRead.PathComparer);
        var projects = ProjectFiles(root);
        foreach (var file in named)
        {
            if (taken.Contains(Physical(file)))
            {
                continue;
            }

            var (projectFile, refusal) = ProjectOf(file, projects);
            if (projectFile is null)
            {
                resolution.Skipped.Add($"--restore-output '{file}' was skipped: {refusal}.");
                continue;
            }

            taken.Add(Physical(file));
            resolution.Accepted.Add(new RestoreOutputFile(file, projectFile));
        }

        return resolution;
    }

    private static string Physical(string path) => SafeFileRead.TryResolvePhysicalPath(path) ?? path;

    private static List<string> ProjectFiles(string root) =>
        ProjectFilePatterns
            .SelectMany(pattern => SafeFileRead.EnumerateTreeFiles(root, pattern))
            .Where(project => !PathSegments.IsUnderNodeModules(root, project))
            .ToList();

    /// <summary>The project file of the tree that a named file was restored for, or why there is none.</summary>
    private static (string? ProjectFile, string Refusal) ProjectOf(string file, List<string> projects)
    {
        if (!SafeFileRead.PathComparer.Equals(System.IO.Path.GetFileName(file), FileName))
        {
            return (null, $"the file is not named {FileName}");
        }

        if (!File.Exists(file))
        {
            return (null, Directory.Exists(file) ? "it is a directory" : "the file does not exist");
        }

        if (!SafeFileRead.TryReadAllText(file, out var content))
        {
            return (null, "it could not be read as a regular file");
        }

        string? recorded;
        try
        {
            using var document = JsonDocument.Parse(content);
            recorded = RecordedProjectPath(document.RootElement);
        }
        catch (JsonException)
        {
            return (null, "it is not valid JSON");
        }

        if (string.IsNullOrWhiteSpace(recorded))
        {
            return (null, "it records no project (project.restore.projectPath)");
        }

        return MatchingProject(recorded, projects) is { } projectFile
            ? (projectFile, string.Empty)
            : (null, $"its project '{recorded}' is not a project file of the scanned tree");
    }

    /// <summary>
    ///     The tree's project file that <paramref name="recorded" /> names, compared by physical
    ///     path, so a link on the way to the tree (/tmp and /private/tmp) does not matter. The
    ///     recorded path is file content: a network path is never probed, and only a path with
    ///     the file name of one of the tree's projects is.
    /// </summary>
    private static string? MatchingProject(string recorded, List<string> projects)
    {
        var path = recorded.Replace('\\', System.IO.Path.DirectorySeparatorChar);
        if (path.StartsWith(new string(System.IO.Path.DirectorySeparatorChar, 2), StringComparison.Ordinal)
            || !System.IO.Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var fileName = System.IO.Path.GetFileName(path);
        var sameName = projects
            .Where(project => SafeFileRead.PathComparer.Equals(System.IO.Path.GetFileName(project), fileName))
            .ToList();
        if (sameName.Count == 0 || SafeFileRead.TryResolvePhysicalPath(path) is not { } physical)
        {
            return null;
        }

        return sameName.FirstOrDefault(project => SafeFileRead.PathComparer.Equals(Physical(project), physical));
    }

    /// <summary>The <c>project.restore.projectPath</c> of an assets file, or null.</summary>
    internal static string? RecordedProjectPath(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object
        && project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object
        && restore.TryGetProperty("projectPath", out var projectPath) && projectPath.ValueKind == JsonValueKind.String
            ? projectPath.GetString()
            : null;

    private sealed class Scope(Selection? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
