using System.Globalization;

namespace Depscan.Assemblies;

/// <summary>
///     The files the assembly inventory left out or read in part, written as one diagnostic line per
///     cause that names every file, so that a tree with hundreds of them stays readable.
/// </summary>
internal sealed class AssemblyInventoryLosses(Func<string, string> relativeToRoot)
{
    /// <summary>The start of every line written here, so that other commands can carry them.</summary>
    internal const string Prefix = "Assembly inventory: ";

    private const int ReasonsShown = 4;

    private readonly SortedDictionary<string, SortedSet<string>> _files = new(StringComparer.Ordinal);

    public void NotRead(string file, string reason)
    {
        var declared = AssemblyImage.DeclaredPublicMembers(file);
        var detail = declared is > 0 ? Count(declared.Value, "public member", "declares ") : null;
        Record($"not read, so none of these files' members are listed ({reason})", file, detail);
    }

    public void Add(AssemblyRead read)
    {
        if (read.Complete || read.IsReferenceAssembly)
        {
            return;
        }

        if (read.LoadFailure is not null)
        {
            NotRead(read.FilePath, read.LoadFailure);
            return;
        }

        Record($"read in part ({Summarize(read)})", read.FilePath, Detail(read));
    }

    /// <summary>A file whose assembly identity another file already stood for.</summary>
    public void SameIdentity(string file, string readFile)
    {
        // Two files with one module version id come from one compilation, so nothing is lost.
        if (AssemblyImage.ModuleVersionId(file) is { } id && id == AssemblyImage.ModuleVersionId(readFile))
        {
            return;
        }

        if (AssemblyImage.IsReferenceAssembly(file))
        {
            return;
        }

        Record("not read, because another file with the same assembly identity was read in its place",
            file, $"read {relativeToRoot(readFile)}");
    }

    public void WriteTo(ICollection<string> diagnostics)
    {
        foreach (var (cause, files) in _files)
        {
            diagnostics.Add($"{Prefix}{cause}: {string.Join(", ", files)}.");
        }
    }

    private void Record(string cause, string file, string? detail)
    {
        if (!_files.TryGetValue(cause, out var files))
        {
            _files[cause] = files = new SortedSet<string>(StringComparer.Ordinal);
        }

        var name = relativeToRoot(file);
        files.Add(detail is null ? name : $"{name} ({detail})");
    }

    private static string? Detail(AssemblyRead read)
    {
        var parts = new List<string>();
        if (read.LostMembers > 0)
        {
            parts.Add(Count(read.LostMembers, "member", string.Empty) + " left out");
        }

        if (read.LostTypes > 0)
        {
            var declared = read.LostTypeMembers is { } members
                ? ", declaring " + Count(members, "public member", string.Empty)
                : string.Empty;
            parts.Add(Count(read.LostTypes, "type", string.Empty) + " not loaded" + declared);
        }

        if (read.DegradedRows > 0)
        {
            parts.Add(Count(read.DegradedRows, "row", string.Empty) + " with attributes or base types not read");
        }

        if (read.EntryPointLost)
        {
            parts.Add("entry point not read");
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    // Every missing assembly is named; the other causes, such as one per unloadable type, are capped.
    private static string Summarize(AssemblyRead read)
    {
        var missing = read.MissingDependencies.ToList();
        var parts = new List<string>();
        if (missing.Count > 0)
        {
            var noun = missing.Count == 1 ? "missing dependency " : "missing dependencies ";
            parts.Add(noun + string.Join(", ", missing));
        }

        parts.AddRange(read.Reasons.Take(ReasonsShown));
        if (read.Reasons.Count > ReasonsShown)
        {
            parts.Add(Count(read.Reasons.Count - ReasonsShown, "cause", "and ", " more"));
        }

        return string.Join("; ", parts);
    }

    private static string Count(int count, string noun, string before, string adjective = "")
        => string.Create(CultureInfo.InvariantCulture,
            $"{before}{count}{adjective} {noun}{(count == 1 ? string.Empty : "s")}");
}
