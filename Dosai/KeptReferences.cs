namespace Depscan;

/// <summary>
///     What the source compilations kept for each assembly simple name, by origin and assembly
///     version (issue #148). A record that bound an assembly the tree's build or restore output
///     did not supply, or bound another version of it than the tree's copy, bound a framework
///     reference, and no package the tree merely names may be credited with its call.
///     The tree's copies are keyed by name and version, not by name alone: a mixed tree compiles
///     one reference set per target family, and the net48 family keeping a package's
///     System.Memory 4.0.1.2 must not make the net8.0 family's calls into the framework's
///     System.Memory 8.0.0.0 look tree-bound. Versions are read from the files on first use.
///     Built once before any record resolves and only read afterwards, from many threads.
/// </summary>
internal sealed class KeptReferences
{
    private readonly Dictionary<string, List<Lazy<Version?>>> _tree = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Lazy<Version?>>> _framework = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<Lazy<Version?>>>.AlternateLookup<ReadOnlySpan<char>>? _treeBySpan;
    private Dictionary<string, List<Lazy<Version?>>>.AlternateLookup<ReadOnlySpan<char>>? _frameworkBySpan;

    public static KeptReferences From(IEnumerable<CompilationReferenceSet> sets)
    {
        var kept = new KeptReferences();
        foreach (var set in sets)
        {
            kept.Add(set.KeptVersions());
        }

        kept.Index();
        return kept;
    }

    /// <summary>A registry of the given tree files only (a test hook for <see cref="PackageUrlResolver.RegisterTreeBindings" />).</summary>
    public static KeptReferences FromTreeFiles(IEnumerable<(string Name, string Path)> bindings)
    {
        var kept = new KeptReferences();
        kept.Add(bindings.Select(binding =>
        {
            var file = binding.Path;
            return (binding.Name, false, new Lazy<Version?>(() => CompilationReferenceSet.ReadVersion(file), LazyThreadSafetyMode.ExecutionAndPublication));
        }));
        kept.Index();
        return kept;
    }

    /// <summary>A new registry holding this one's references and <paramref name="other" />'s (a data-flow run registers one set after another).</summary>
    public KeptReferences Merge(KeptReferences other)
    {
        var merged = new KeptReferences();
        merged.Add(Entries(_tree, false).Concat(Entries(_framework, true)).Concat(Entries(other._tree, false)).Concat(Entries(other._framework, true)));
        merged.Index();
        return merged;
    }

    private static IEnumerable<(string Name, bool IsFramework, Lazy<Version?> Version)> Entries(Dictionary<string, List<Lazy<Version?>>> table, bool framework) =>
        table.SelectMany(entry => entry.Value.Select(version => (entry.Key, framework, version)));

    private void Add(IEnumerable<(string Name, bool IsFramework, Lazy<Version?> Version)> kept)
    {
        foreach (var (name, isFramework, version) in kept)
        {
            if (name.Length == 0)
            {
                continue;
            }

            var table = isFramework ? _framework : _tree;
            if (!table.TryGetValue(name, out var versions))
            {
                versions = [];
                table[name] = versions;
            }

            versions.Add(version);
        }
    }

    private void Index()
    {
        _treeBySpan = _tree.GetAlternateLookup<ReadOnlySpan<char>>();
        _frameworkBySpan = _framework.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    ///     Whether a record's bound assembly is one no tree copy supplies: its name is not among
    ///     the tree's kept references, or the identity names a version none of the tree's copies
    ///     has. An identity with no version (a bare module file name) is judged by name alone, and
    ///     so is a copy whose version cannot be read. A record that names no assembly is not bound
    ///     to a framework reference.
    /// </summary>
    public bool IsFrameworkBound(string? assembly, string? module)
    {
        var name = PackageUrlResolver.SimpleAssemblyName(module);
        if (name.Length == 0)
        {
            name = PackageUrlResolver.SimpleAssemblyName(assembly);
        }

        if (name.Length == 0)
        {
            return false;
        }

        if (!_tree.TryGetValue(name, out var versions))
        {
            return true;
        }

        if (!PackageUrlResolver.TryReadBoundVersion(assembly, out var bound) && !PackageUrlResolver.TryReadBoundVersion(module, out bound))
        {
            return false;
        }

        foreach (var version in versions)
        {
            if (version.Value is not { } kept || kept == bound)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether any tree copy of the simple name was kept, whatever its version.</summary>
    public bool HasTreeCopy(ReadOnlySpan<char> name) => _treeBySpan is { } lookup && lookup.ContainsKey(name);

    /// <summary>
    ///     The assembly version of the framework reference kept for a simple name (the highest,
    ///     when several target families kept one each); null when no framework reference of the
    ///     name was kept or its file cannot be read.
    /// </summary>
    public Version? FrameworkVersion(ReadOnlySpan<char> name)
    {
        if (_frameworkBySpan is not { } lookup || !lookup.TryGetValue(name, out var versions))
        {
            return null;
        }

        Version? highest = null;
        foreach (var version in versions)
        {
            if (version.Value is { } read && (highest is null || read > highest))
            {
                highest = read;
            }
        }

        return highest;
    }
}
