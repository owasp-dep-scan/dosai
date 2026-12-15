using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Depscan;

/// <summary>
///     One resolved package fact: which kind of source produced the purl, and for which project
///     (the project directory relative to the scan root, <c>.</c> for the root itself; null for a
///     source outside every project, such as a solution-level <c>paket.lock</c>).
/// </summary>
public sealed record PackageResolutionFact(string Name, string Version, string Purl, string Source, string Confidence, string? Project = null);

public sealed partial class PackageUrlResolver
{
    private static readonly (string Prefix, string PackageName)[] SystemPackagePrefixes =
    [
        ("System.Diagnostics.Process", "System.Diagnostics.Process"),
        ("System.IO.FileStream", "System.IO.FileSystem"),
        ("System.IO.File", "System.IO.FileSystem"),
        ("System.IO.Directory", "System.IO.FileSystem"),
        ("System.IO.Path", "System.IO.FileSystem"),
        ("System.Net.Http", "System.Net.Http"),
        ("System.Net.WebUtility", "System.Net.WebUtility"),
        ("System.Reflection.Assembly", "System.Reflection"),
        ("System.Security.Cryptography.X509Certificates", "System.Security.Cryptography.X509Certificates"),
        ("System.Security.Cryptography", "System.Security.Cryptography.Algorithms"),
        ("System.Text.Json", "System.Text.Json"),
        ("System.Text.RegularExpressions", "System.Text.RegularExpressions"),
        ("System.Console", "System.Console"),
        ("System.Uri", "System.Runtime"),
        ("System.Type", "System.Runtime"),
        ("System.String", "System.Runtime"),
        ("System.Collections", "System.Collections"),
        ("System.Linq", "System.Linq"),
        ("System.Threading.Tasks", "System.Threading.Tasks"),
        ("System.Threading", "System.Threading"),
        ("System", "System.Runtime")
    ];

    /// <summary>
    ///     <see cref="SystemPackagePrefixes" /> by prefix, with each entry's list position (the
    ///     first matching entry wins) and its purl built once.
    /// </summary>
    private static readonly Dictionary<string, (int Order, string Purl)> SystemPackagePurls = SystemPackagePrefixes
        .Select((entry, order) => (entry.Prefix, Order: order, Purl: $"pkg:nuget/{EscapePurl(entry.PackageName)}"))
        .ToDictionary(entry => entry.Prefix, entry => (entry.Order, entry.Purl), StringComparer.OrdinalIgnoreCase);

    /// <summary><see cref="SystemPackagePurls" /> probed by span; no prefix longer than its longest key can match.</summary>
    private static readonly Dictionary<string, (int Order, string Purl)>.AlternateLookup<ReadOnlySpan<char>> SystemPackagesBySpan = SystemPackagePurls.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly int LongestSystemPrefix = SystemPackagePurls.Keys.Max(key => key.Length);

    /// <summary>
    ///     The package tables of one resolution scope - the whole tree, one project, or the sources
    ///     outside every project - with the first answer winning inside the scope, in the order the
    ///     sources are read (most trusted first).
    /// </summary>
    private sealed class PackageTables
    {
        private readonly Dictionary<string, string> _assemblyToPurl = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _packageToPurl = new(StringComparer.OrdinalIgnoreCase);

        // The assembly version of the asset that gave an assembly its purl, when the restore
        // output names a file to read it from (issue #148). Read on first use: only a record
        // bound to the framework's copy of a restored name ever asks.
        private readonly Dictionary<string, Lazy<Version?>> _assemblyVersions = new(StringComparer.OrdinalIgnoreCase);

        // Assemblies the project references by file, by simple name, with the path as written.
        private readonly Dictionary<string, string> _directReferences = new(StringComparer.OrdinalIgnoreCase);

        // The tables probed by span, so a probe never cuts a substring; and the longest name
        // registered, past which no dotted prefix can match one.
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _assembliesBySpan;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _packagesBySpan;
        private readonly Dictionary<string, Lazy<Version?>>.AlternateLookup<ReadOnlySpan<char>> _assemblyVersionsBySpan;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _directReferencesBySpan;
        private int _longestName;

        public PackageTables(string? label)
        {
            Label = label;
            _assembliesBySpan = _assemblyToPurl.GetAlternateLookup<ReadOnlySpan<char>>();
            _packagesBySpan = _packageToPurl.GetAlternateLookup<ReadOnlySpan<char>>();
            _assemblyVersionsBySpan = _assemblyVersions.GetAlternateLookup<ReadOnlySpan<char>>();
            _directReferencesBySpan = _directReferences.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        /// <summary>The project directory relative to the scan root, or null for the tree-wide and outside-every-project tables.</summary>
        public string? Label { get; }

        /// <summary>
        ///     The scope read a source that lists the project's whole package closure - restore
        ///     output (<c>project.assets.json</c>, <c>*.deps.json</c>), a <c>packages.lock.json</c>
        ///     or a <c>packages.config</c> - so a package missing from these tables is not one the
        ///     project uses, and its records never borrow another project's (issue #82). Project
        ///     file references alone are only the direct ones and keep the tree-wide fallback, and
        ///     so does an assembly the project references by file (<see cref="IsDirectReference" />).
        /// </summary>
        public bool HasPackageClosure { get; set; }

        /// <summary>
        ///     Assemblies the project file references by file (<c>&lt;Reference&gt;</c> with a hint
        ///     path), by simple name, each with its path as written: a checked-in or vendored DLL
        ///     the compiler resolves outside the package closure.
        /// </summary>
        public IReadOnlyDictionary<string, string> DirectReferences => _directReferences;

        public void AddDirectReference(string assemblyName, string path) => _directReferences.TryAdd(assemblyName, path);

        /// <summary>
        ///     Whether <paramref name="name" /> is an assembly the project references by file. Its
        ///     package closure says nothing about such an assembly, so it still resolves through
        ///     the tree's packages, as a project without a known closure does.
        /// </summary>
        public bool IsDirectReference(ReadOnlySpan<char> name) => _directReferences.Count > 0 && _directReferencesBySpan.ContainsKey(name);

        /// <summary>The version each package resolves to in this scope, and the source that gave it.</summary>
        public Dictionary<string, (string Version, string Source)> PackageVersions { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Versions this scope's other sources gave a package, against <see cref="PackageVersions" />.</summary>
        public Dictionary<string, List<(string Version, string Source)>> VersionConflicts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddPackage(string packageName, string version, string source, string purl)
        {
            // Two sources of one scope disagreeing on a version: the purl keeps the first (most
            // trusted) source's answer, and the other answers are collected for one diagnostic.
            if (PackageVersions.TryGetValue(packageName, out var existing) && !string.IsNullOrEmpty(existing.Version) && !string.IsNullOrEmpty(version) && !string.Equals(existing.Version, version, StringComparison.OrdinalIgnoreCase))
            {
                if (!VersionConflicts.TryGetValue(packageName, out var conflicts))
                {
                    conflicts = [];
                    VersionConflicts[packageName] = conflicts;
                }

                conflicts.Add((version, source));
            }
            else if (!string.IsNullOrEmpty(version))
            {
                PackageVersions.TryAdd(packageName, (version, source));
            }

            // Only the package's own name: its last segment (`Console` of Serilog.Sinks.Console,
            // `Azure` of Microsoft.Data.SqlClient.Extensions.Azure) names other code entirely.
            _packageToPurl.TryAdd(packageName, purl);
            _longestName = Math.Max(_longestName, packageName.Length);
        }

        public void AddAssembly(string assemblyName, string purl, Lazy<Version?>? version = null)
        {
            if (_assemblyToPurl.TryAdd(assemblyName, purl) && version is not null)
            {
                _assemblyVersions[assemblyName] = version;
            }

            _longestName = Math.Max(_longestName, assemblyName.Length);
        }

        /// <summary>An assembly or module name: an assembly the package ships, else a package of that name.</summary>
        public bool TryGetAssembly(ReadOnlySpan<char> name, out string? purl) => _assembliesBySpan.TryGetValue(name, out purl) || _packagesBySpan.TryGetValue(name, out purl);

        /// <summary>
        ///     Whether the scope's restore output evidences an assembly of this simple name - what
        ///     a package ships for the target, not a package that merely shares its name. A record
        ///     bound to the framework's copy of a name the project restores keeps that project's
        ///     answer (issue #81's union-binding contract); a record bound to a framework assembly
        ///     the closure only names must not take the package's purl (issue #148).
        /// </summary>
        public bool TryGetAssemblyFromRestoreOutput(ReadOnlySpan<char> name, out string? purl, out Lazy<Version?>? version)
        {
            version = null;
            if (!_assembliesBySpan.TryGetValue(name, out purl))
            {
                return false;
            }

            if (_assemblyVersionsBySpan.TryGetValue(name, out var known))
            {
                version = known;
            }

            return true;
        }

        /// <summary>A qualified-name prefix: a package of that name, else an assembly a package ships under it.</summary>
        public bool TryGetPrefix(ReadOnlySpan<char> name, out string? purl)
        {
            purl = null;
            return name.Length <= _longestName && (_packagesBySpan.TryGetValue(name, out purl) || _assembliesBySpan.TryGetValue(name, out purl));
        }
    }

    // Every source feeds the tree-wide tables (the answer for a record outside any project with
    // package sources, and for records shared by projects, such as an external call-graph node)
    // and the tables of the project it belongs to. A record inside a project resolves against
    // that project's tables first, step by step, so two projects restoring two versions of one
    // package each keep their own version (issue #72).
    private readonly PackageTables _tree = new(null);
    private readonly PackageTables _outsideProjects = new(null);
    private readonly Dictionary<string, PackageTables> _projectTables = new(SafeFileRead.PathComparer);
    // Restore-output directories and the project each one named, for an artifacts layout's
    // bin/<project>/ build output, which has no project file above it.
    private readonly Dictionary<string, PackageTables> _tablesByAssetsDirectory = new(SafeFileRead.PathComparer);
    private readonly HashSet<string> _projectDirectories = new(SafeFileRead.PathComparer);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PackageTables?> _tablesByLocation = new(StringComparer.Ordinal);
    // The package folders the tree's restore output declares (project.assets.json
    // packageFolders), as full paths inside the scan root. A file found under one is the
    // packages' own content (issue #160), even when no restore table names the file.
    private readonly List<string> _restorePackageFolders = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _packageFolderPurlsByPath = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _packageFoldersByPath = new(StringComparer.Ordinal);
    private string _root = string.Empty;

    private PackageUrlResolver()
    {
    }

    /// <summary>Per-source resolution facts (which lock/config file produced each purl, for which project) for downstream trust decisions.</summary>
    public List<PackageResolutionFact> ResolutionFacts { get; } = [];

    /// <summary>Best-effort diagnostics: files consumed, then <see cref="VersionDiagnostics" /> (see docs/THREAT_MODEL.md).</summary>
    public List<string> Diagnostics { get; } = [];

    /// <summary>
    ///     Packages that resolve to different versions in different projects, and sources of one
    ///     project that disagree on a version. Every report carries these.
    /// </summary>
    public List<string> VersionDiagnostics { get; } = [];

    public static PackageUrlResolver Create(string path)
    {
        var resolver = new PackageUrlResolver();
        var root = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return resolver;
        }

        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        resolver._root = root;
        var projectFiles = SafeEnumerateFiles(root, "*.csproj").Concat(SafeEnumerateFiles(root, "*.vbproj")).Concat(SafeEnumerateFiles(root, "*.fsproj")).ToList();
        foreach (var projectFile in projectFiles)
        {
            if (Path.GetDirectoryName(projectFile) is { } projectDirectory)
            {
                resolver._projectDirectories.Add(projectDirectory);
            }
        }

        // Sources in order of trust. Lock files are reproducible, so they win over restore
        // outputs; project-file references are lowest (versions may be floating or absent).
        foreach (var lockFile in SafeEnumerateFiles(root, "packages.lock.json"))
        {
            resolver.ReadPackagesLockJson(lockFile);
        }

        foreach (var paketLock in SafeEnumerateFiles(root, "paket.lock"))
        {
            resolver.ReadPaketLock(paketLock);
        }

        foreach (var packagesConfig in SafeEnumerateFiles(root, "packages.config"))
        {
            resolver.ReadPackagesConfig(packagesConfig);
        }

        foreach (var assetsFile in SafeEnumerateFiles(root, "project.assets.json"))
        {
            resolver.ReadProjectAssets(assetsFile);
        }

        foreach (var depsFile in SafeEnumerateFiles(root, "*.deps.json"))
        {
            resolver.ReadDepsJson(depsFile);
        }

        foreach (var projectFile in projectFiles)
        {
            resolver.ReadProjectReferences(projectFile);
        }

        resolver.AddVersionDiagnostics();
        resolver.Diagnostics.AddRange(resolver.VersionDiagnostics);
        return resolver;
    }

    /// <summary>
    ///     One line per package that resolves to more than one version across projects - each
    ///     project's records carry its own version, which a reader of a single purl would not
    ///     guess - and one per package whose sources disagree inside one project (the purl keeps
    ///     the most-trusted source's answer). Per-project lines name at most
    ///     <see cref="MaxProjectsPerVersion" /> projects per version.
    /// </summary>
    private void AddVersionDiagnostics()
    {
        var scopes = _projectTables.Values.OrderBy(tables => tables.Label, StringComparer.Ordinal).Append(_outsideProjects).ToList();
        var packageNames = scopes.SelectMany(tables => tables.PackageVersions.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var packageName in packageNames)
        {
            var versions = scopes
                .Where(tables => tables.PackageVersions.ContainsKey(packageName))
                .GroupBy(tables => tables.PackageVersions[packageName].Version, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (versions.Count < 2)
            {
                continue;
            }

            var detail = string.Join(", ", versions.Select(group =>
            {
                var labels = group.Select(tables => tables.Label ?? "outside any project").ToList();
                var named = string.Join(", ", labels.Take(MaxProjectsPerVersion));
                return labels.Count > MaxProjectsPerVersion
                    ? string.Create(CultureInfo.InvariantCulture, $"{group.Key} ({named} and {labels.Count - MaxProjectsPerVersion} more)")
                    : $"{group.Key} ({named})";
            }));
            VersionDiagnostics.Add($"Package {packageName} resolves to {versions.Count.ToString(CultureInfo.InvariantCulture)} versions across projects: {detail}. Each project's records carry its own version; records outside those projects carry {_tree.PackageVersions.GetValueOrDefault(packageName).Version}, and so does a call-graph node shared by them, unless every call site of the node sits in a project with a known package closure and those sites agree (the node then carries their answer).");
        }

        foreach (var tables in scopes)
        {
            foreach (var (packageName, conflicts) in tables.VersionConflicts.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                var detail = string.Join(", ", conflicts.Distinct().Select(conflict => $"{conflict.Source} says {conflict.Version}"));
                var kept = tables.PackageVersions.GetValueOrDefault(packageName);
                VersionDiagnostics.Add($"PURL version ambiguity for {packageName} in {tables.Label ?? "sources outside any project"}: {detail}; keeping {kept.Version} from {kept.Source}.");
            }
        }

        // A file reference in a project with a known closure takes the tree's purl for its name:
        // the package is evidenced by another project, its version is not by the file.
        foreach (var tables in scopes.Where(tables => tables.HasPackageClosure && tables.DirectReferences.Count > 0))
        {
            var borrowed = tables.DirectReferences
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Where(pair => !tables.TryGetAssembly(pair.Key, out _))
                .Select(pair => _tree.TryGetAssembly(pair.Key, out var purl) ? $"{pair.Key} ({pair.Value}) as {purl}" : null)
                .OfType<string>()
                .ToList();
            if (borrowed.Count > 0)
            {
                VersionDiagnostics.Add($"Project {tables.Label} references assemblies by file outside its package closure, and their records take the purl other projects restore for that name; the version is not read from the file: {string.Join(", ", borrowed)}.");
            }
        }
    }

    private const int MaxProjectsPerVersion = 10;

    /// <summary>
    ///     One line naming the projects whose calls a source compilation binds against another
    ///     project's version of a package, or null when there are none. A compilation references one
    ///     copy of each assembly for the whole tree, the highest version (issue #81), and a call keeps
    ///     the purl of its own project's closure: a project that restores 9.0.10 of a package whose
    ///     11.0.0 copy another project's output holds binds against the 11.0.0 API surface and
    ///     reports 9.0.10. Per-project reference sets would remove the mismatch; this names it.
    /// </summary>
    /// <param name="treeBindings">The tree's copies the compilation kept (<see cref="CompilationReferenceSet.TreeBindings" />).</param>
    /// <param name="includesProjectDirectory">
    ///     Limits the projects the note compares to those it accepts (by project directory): a
    ///     mixed tree compiles one set per family, and a set answers for its own projects only.
    /// </param>
    public string? UnionBindingDiagnostic(IEnumerable<(string Name, string Path)> treeBindings, Func<string, bool>? includesProjectDirectory = null)
    {
        var projectTables = includesProjectDirectory is null
            ? _projectTables.Values.ToList()
            : _projectTables.Where(entry => includesProjectDirectory(entry.Key)).Select(entry => entry.Value).ToList();
        if (projectTables.Count < 2)
        {
            return null;
        }

        var details = new List<string>();
        var mismatched = 0;
        foreach (var (name, path) in treeBindings.OrderBy(binding => binding.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Cheap first: a name no project's packages ship has nothing to disagree with.
            if (!_tree.TryGetAssembly(name, out _) || BoundPurl(name, path) is not { } bound)
            {
                continue;
            }

            var projects = projectTables
                .Select(tables => (tables.Label, Own: tables.TryGetAssembly(name, out var own) ? own : null))
                .Where(project => project.Own is not null && !string.Equals(project.Own, bound.Purl, StringComparison.OrdinalIgnoreCase))
                .OrderBy(project => project.Label, StringComparer.Ordinal)
                .Select(project => $"{project.Label} ({project.Own})")
                .ToList();
            if (projects.Count == 0)
            {
                continue;
            }

            mismatched++;
            if (details.Count < MaxProjectsPerVersion)
            {
                var named = string.Join(", ", projects.Take(MaxProjectsPerVersion));
                var more = projects.Count > MaxProjectsPerVersion ? string.Create(CultureInfo.InvariantCulture, $" and {projects.Count - MaxProjectsPerVersion} more") : string.Empty;
                var version = CompilationReferenceSet.ReadVersion(path) is { } assemblyVersion ? $" {assemblyVersion}" : string.Empty;
                details.Add($"{name}{version} from {bound.Where} ({bound.Purl}) for {named}{more}");
            }
        }

        if (mismatched == 0)
        {
            return null;
        }

        var moreNames = mismatched > details.Count ? string.Create(CultureInfo.InvariantCulture, $"; and {mismatched - details.Count} more assemblies") : string.Empty;
        return $"The source compilation references one copy of each assembly for the whole tree, so calls in some projects bind against another project's version of a package while keeping their own project's purl: {string.Join("; ", details)}{moreNames}.";
    }

    /// <summary>
    ///     The purl of the package a kept reference's file belongs to, and where the file is: a
    ///     restore-cache file by its folders (<c>&lt;id&gt;/&lt;version&gt;/lib/...</c>), a file in the
    ///     tree by its own project's tables alone (the tree-wide answer would be a guess). Null when
    ///     neither says.
    /// </summary>
    private (string Purl, string Where)? BoundPurl(string name, string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!fullPath.StartsWith(_root + Path.DirectorySeparatorChar, SafeFileRead.PathComparison))
        {
            if (GlobalPackagesFolderOf(fullPath) is not var (id, version))
            {
                return null;
            }

            // The folders are lowercased; a project that restores that version has the package's casing.
            var fromFolders = BuildNuGetPurl(id, version);
            var cased = _projectTables.Values
                .Select(tables => tables.TryGetAssembly(name, out var own) ? own : null)
                .FirstOrDefault(own => string.Equals(own, fromFolders, StringComparison.OrdinalIgnoreCase));
            return (cased ?? fromFolders, "the restore cache");
        }

        return TablesForLocation(fullPath) is { } tables && tables.TryGetAssembly(name, out var purl) && purl is not null
            ? (purl, SourceDocumentPaths.RelativePath(_root, Path.GetDirectoryName(fullPath) ?? fullPath))
            : null;
    }

    /// <summary>The package and version of a file in a global packages folder: <c>&lt;id&gt;/&lt;version&gt;/</c> above its <c>lib</c>, <c>ref</c> or <c>runtimes</c> directory.</summary>
    private static (string Id, string Version)? GlobalPackagesFolderOf(string path)
    {
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var index = segments.Length - 2; index >= 2; index--)
        {
            if ((segments[index].Equals("lib", StringComparison.OrdinalIgnoreCase) || segments[index].Equals("ref", StringComparison.OrdinalIgnoreCase) || segments[index].Equals("runtimes", StringComparison.OrdinalIgnoreCase))
                && PackageFolderVersionRegex().IsMatch(segments[index - 1]))
            {
                return (segments[index - 2], segments[index - 1]);
            }
        }

        return null;
    }

    /// <summary>
    ///     The tables of the project a source file belongs to: the project its restore output names
    ///     (when that project is in the tree), else the nearest directory at or above the file that
    ///     holds a project file; the outside-every-project tables when there is none.
    /// </summary>
    private PackageTables TablesForSource(string filePath, string? projectPath = null)
    {
        string? directory = null;
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            try
            {
                var named = Path.GetDirectoryName(Path.GetFullPath(projectPath));
                directory = named is not null && _projectDirectories.Contains(named) ? named : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                directory = null;
            }
        }

        directory ??= NearestProjectDirectory(Path.GetDirectoryName(filePath));
        if (directory is null)
        {
            return _outsideProjects;
        }

        if (!_projectTables.TryGetValue(directory, out var tables))
        {
            var relative = SourceDocumentPaths.RelativePath(_root, directory);
            tables = new PackageTables(relative);
            _projectTables[directory] = tables;
        }

        return tables;
    }

    /// <summary>
    ///     For build output in an artifacts layout (<c>artifacts/bin/&lt;project&gt;/...</c>), the
    ///     restore-output directory beside it (<c>artifacts/obj/&lt;project&gt;</c>), whose
    ///     <c>project.assets.json</c> names the project; null for any other path.
    /// </summary>
    private string? ArtifactsRestoreDirectory(string filePath)
    {
        var segments = Path.GetRelativePath(_root, filePath).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var index = segments.Length - 3; index >= 0; index--)
        {
            if (string.Equals(segments[index], "bin", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine([_root, .. segments[..index], "obj", segments[index + 1]]);
            }
        }

        return null;
    }

    /// <summary>The nearest directory at or above <paramref name="directory" />, within the scan root, that holds a project file.</summary>
    private string? NearestProjectDirectory(string? directory)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            if (_projectDirectories.Contains(current))
            {
                return current;
            }

            if (string.Equals(current, _root, comparison) || !current.StartsWith(_root, comparison))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Whether a record at <paramref name="location" /> resolves against its own project's tables.</summary>
    public bool IsProjectScoped(string? location) => TablesForLocation(location) is not null;

    /// <summary>
    ///     Whether a record at <paramref name="location" /> resolves in its own project alone: the
    ///     project's package closure is known, so the tree-wide tables never answer for it.
    /// </summary>
    public bool IsClosedProjectScope(string? location) => TablesForLocation(location) is { HasPackageClosure: true };

    /// <summary>
    ///     The project tables for a record's file (a path relative to the scan root, or absolute),
    ///     memoized per path: null when the tree has no project-scoped sources, the record has no
    ///     file, or its project has no package sources of its own.
    /// </summary>
    private PackageTables? TablesForLocation(string? location)
    {
        if (_projectTables.Count == 0 || string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        return _tablesByLocation.GetOrAdd(location, static (key, resolver) =>
        {
            try
            {
                var fullPath = Path.GetFullPath(Path.IsPathFullyQualified(key) ? key : Path.Combine(resolver._root, key));
                var directory = resolver.NearestProjectDirectory(Path.GetDirectoryName(fullPath));
                return directory is not null && resolver._projectTables.TryGetValue(directory, out var tables) ? tables : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }, this);
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root, string searchPattern)
    {
        try
        {
            // Sorted: within a scope the first source read wins, and the file system's enumeration
            // order must not decide which one that is. An npm package's deps.json names versions
            // the tree's projects never restore, so its tables never read node_modules (issue
            // #153); a scan root inside node_modules keeps working, like every other reader.
            return SafeFileRead.EnumerateTreeFiles(root, searchPattern)
                .Where(file => !PathSegments.IsUnderNodeModules(root, file))
                .Order(StringComparer.Ordinal).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (ArgumentException)
        {
            return [];
        }
    }

    /// <param name="location">
    ///     The record's file, relative to the scan root or absolute: a record inside a project
    ///     with package sources resolves against that project's tables first, at every step, so it
    ///     carries the version its own project restores.
    /// </param>
    /// <param name="boundToTreeAssembly">
    ///     Whether the record's assembly or module identity is one the compilation kept from the
    ///     tree's build or restore output. A call whose bound assembly came from the framework
    ///     references must not credit a package the tree merely names (issue #148): a
    ///     System.Net.Http 4.3.0 reference beside a net11.0 app does not put 4.3.0's code in the
    ///     process, and the package lookup for the bound name would still report it as reached.
    ///     With this set, only the versionless framework fallback (<c>pkg:nuget/System.*</c> from
    ///     the qualified name) may answer, and only the qualified-name lookups that do not consult
    ///     the package tables are skipped - the tables' other records keep the old answer.
    /// </param>
    /// <remarks>
    ///     Runs for every method, call, node and edge of a scan, millions of times on a large tree,
    ///     so it allocates nothing it does not return: the candidate names are cut out of the
    ///     inputs directly (no split of the whole symbol on every dot), and the namespace-prefix
    ///     tables are probed with the qualified name's own dotted prefixes instead of walking every
    ///     known package with a concatenated <c>prefix + "."</c> per entry. It only reads the
    ///     tables (the per-location memo is concurrent), so enrichment calls it from many threads.
    /// </remarks>
    public string? Resolve(string? assembly = null, string? module = null, string? symbol = null, string? namespaceName = null, string? typeName = null, string? location = null, bool boundToTreeAssembly = false)
    {
        var project = TablesForLocation(location);
        if (!boundToTreeAssembly && (TryResolveAssembly(project, AssemblyCandidate(assembly), out var purl) || TryResolveAssembly(project, AssemblyCandidate(module), out purl)))
        {
            return purl;
        }

        // A record bound to an assembly its project references by file, which no package names,
        // is that file's (issue #157): a vendored FakeNoda.dll that declares NodaTime.Instant is
        // not the NodaTime package, so the qualified-name match below must not credit it.
        if (!boundToTreeAssembly && project is not null && (project.IsDirectReference(AssemblyCandidate(assembly)) || project.IsDirectReference(AssemblyCandidate(module))))
        {
            return null;
        }

        // A record whose file sits in a package repository folder is that package's own content,
        // its tools included (issue #160): the folder names the package when no restore metadata
        // names the file, and the qualified-name match below must not guess over that answer.
        if (!boundToTreeAssembly && ResolvePackageFolderAssembly(location) is { } folderPurl)
        {
            return folderPurl;
        }

        // A framework-bound record keeps the restore output's assembly evidence, but the
        // package-name fallback and the qualified-name prefix match are closed to it: a package
        // that ships no assembly of the bound name for the target must not take the call.
        // The version the record bound is the display name's; a bare module file name carries
        // none, so both lookups are judged by the identity that has one.
        // When neither carries a version, the framework reference the compilations kept for the
        // name is what the record bound.
        Version? boundVersion = null;
        if (boundToTreeAssembly)
        {
            boundVersion = TryReadBoundVersion(assembly, out var fromAssembly) ? fromAssembly
                : TryReadBoundVersion(module, out var fromModule) ? fromModule
                : _kept?.FrameworkVersion(AssemblyCandidate(assembly).IsEmpty ? AssemblyCandidate(module) : AssemblyCandidate(assembly), FamilyOf(location));
        }

        if (boundToTreeAssembly && (TryResolveRestoredAssembly(project, AssemblyCandidate(assembly), boundVersion, out purl) || TryResolveRestoredAssembly(project, AssemblyCandidate(module), boundVersion, out purl)))
        {
            return purl;
        }

        // A qualified name - the symbol, else the type name, else the namespace - belongs to the
        // longest package (or packaged assembly) name it equals or continues with a dot:
        // Serilog.Sinks.Console.ConsoleSink is Serilog.Sinks.Console's even when Serilog is
        // known too. Nothing shorter than a whole name segment matches.
        string? firstQualifiedName = null;
        if (!boundToTreeAssembly && (TryResolveQualified(project, symbol, ref firstQualifiedName, out purl)
            || TryResolveQualified(project, typeName, ref firstQualifiedName, out purl)
            || TryResolveQualified(project, namespaceName, ref firstQualifiedName, out purl)))
        {
            return purl;
        }

        // A framework-bound record with no restore evidence keeps the versionless framework
        // fallback (pkg:nuget/System.* from the qualified name), which is what the resolution
        // order documents for framework APIs.
        if (firstQualifiedName is null)
        {
            var candidate = symbol ?? typeName ?? namespaceName;
            firstQualifiedName = string.IsNullOrWhiteSpace(candidate) ? null : NormalizeSymbol(candidate);
        }

        return firstQualifiedName is not null && TryResolveSystemPurl(firstQualifiedName, out var systemPurl) ? systemPurl : null;
    }

    /// <summary>
    ///     The restore output's own assembly evidence for one simple name - <see cref="PackageTables.TryGetAssemblyFromRestoreOutput" />
    ///     against the record's project first, then the whole tree under the same closure rule as
    ///     <see cref="TryResolveAssembly" />. A _._ placeholder adds nothing here, so a package
    ///     that provides no assembly for the target never answers.
    /// </summary>
    private bool TryResolveRestoredAssembly(PackageTables? project, ReadOnlySpan<char> candidate, Version? boundVersion, out string? purl)
    {
        purl = null;
        if (candidate.IsEmpty)
        {
            return false;
        }

        if (project is not null && project.TryGetAssemblyFromRestoreOutput(candidate, out purl, out var version))
        {
            return AssetWins(version, boundVersion);
        }

        if ((project is not { HasPackageClosure: true } || project.IsDirectReference(candidate)) && _tree.TryGetAssemblyFromRestoreOutput(candidate, out purl, out version))
        {
            return AssetWins(version, boundVersion);
        }

        return false;
    }

    /// <summary>
    ///     Whether a restored asset's assembly would be the one a record bound, given the version
    ///     the record's identity names (issue #148). The compiler takes the higher assembly
    ///     version of a name offered twice, so a package asset older than the framework copy
    ///     (System.Net.Http 4.3.0's 4.1.1.0 beside the 8.0.0.0 pack) lost the binding, and an
    ///     equal one is the same assembly. A record whose bound version is unknown gives no
    ///     evidence that the asset beat the framework copy, so the asset does not win. An asset
    ///     whose version could not be read was decided when the table was filled
    ///     (<see cref="AssetVersionOf" />): it is the version 0.0.0.0 when the framework
    ///     supersedes its package, and unknown, which keeps the asset, only when it does not.
    ///     An assembly the project references by file has no asset version and is kept.
    /// </summary>
    private static bool AssetWins(Lazy<Version?>? assetVersion, Version? bound)
    {
        if (assetVersion is null)
        {
            return true;
        }

        if (bound is null)
        {
            return false;
        }

        return assetVersion.Value is not { } asset || asset >= bound;
    }

    /// <summary>The <c>Version=</c> of an assembly display name, parsed from the span; false for a file name or a name without one.</summary>
    internal static bool TryReadBoundVersion(string? identity, out Version version)
    {
        version = null!;
        if (string.IsNullOrEmpty(identity))
        {
            return false;
        }

        var span = identity.AsSpan();
        var at = span.IndexOf("Version=", StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var rest = span[(at + "Version=".Length)..];
        var end = rest.IndexOf(',');
        if (end >= 0)
        {
            rest = rest[..end];
        }

        return Version.TryParse(rest.Trim(), out var parsed) && (version = parsed) is not null;
    }

    /// <summary>
    ///     The purl of the package that ships the assembly at <paramref name="assemblyPath" />, by its
    ///     whole simple name (an asset a restore output lists, else a package of that name), its
    ///     own project's tables first; else, when the file sits in a package repository folder,
    ///     that folder's package (<see cref="ResolvePackageFolderAssembly" />); null when nothing
    ///     names it. Unlike <see cref="Resolve" /> there is no qualified-name fallback:
    ///     <c>Contoso.Serilog.Tools.dll</c> is not Serilog's.
    /// </summary>
    public string? ResolvePackagedAssembly(string assemblyPath) =>
        TryResolveAssembly(TablesForLocation(assemblyPath), AssemblyCandidate(assemblyPath), out var purl) ? purl : ResolvePackageFolderAssembly(assemblyPath);

    /// <summary>
    ///     The purl of the package whose repository folder the file sits under (issue #160): a
    ///     folder the tree's restore output declares, else the packages.config repository's
    ///     <c>packages</c> folder, with the package and version taken from the folder above the
    ///     file. <c>packages/<id>.<version>/tools/x.dll</c> is <id> <version>, and so is
    ///     <c>packages/<lowercased id>/<version>/tools/x.dll</c> of a restore into that folder.
    ///     The folder decides, not the assembly name: a package's own tools carry its purl
    ///     though no restore table names them. null when the path is under no package folder.
    /// </summary>
    public string? ResolvePackageFolderAssembly(string? assemblyPath) =>
        string.IsNullOrWhiteSpace(assemblyPath) || !IsAssemblyPath(assemblyPath)
            ? null
            : _packageFolderPurlsByPath.GetOrAdd(assemblyPath, static (path, self) => self.PhysicalPackageFolderOf(path) is { } folder ? BuildNuGetPurl(folder.Name, folder.Version) : null, this);

    /// <summary>
    ///     Whether <paramref name="path" /> names an assembly file. The folder rule answers for
    ///     assemblies only: a source file that happens to sit under a <c>packages/&lt;name&gt;/&lt;version&gt;/</c>
    ///     shaped path (an application checked out under such a folder) is the application's
    ///     code, and its <c>using</c> rows must not take the folder's purl.
    /// </summary>
    /// <summary>Whether a path segment names a package's own content folder (<c>lib</c>, <c>tools</c>, …): a scan root inside one asks about that package.</summary>
    private static bool IsPackageContentSegment(string segment) =>
        segment.Equals("lib", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("ref", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("runtimes", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("contentFiles", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("analyzers", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("build", StringComparison.OrdinalIgnoreCase);

    private static bool IsAssemblyPath(string path) =>
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The package repository folder the file at <paramref name="assemblyPath" /> sits under, the
    ///     folder whose id and version spell the purl <see cref="ResolvePackageFolderAssembly" />
    ///     returns; null when the file is under none. Pure in the path and the declared folders,
    ///     so the per-path memo is a cache of one answer whichever thread computes it.
    /// </summary>
    public string? ResolvePackageFolder(string? assemblyPath) =>
        string.IsNullOrWhiteSpace(assemblyPath)
            ? null
            : _packageFoldersByPath.GetOrAdd(assemblyPath, static (path, self) => self.PhysicalPackageFolderOf(path)?.Folder, this);

    /// <summary>The package folders the tree's restore output declares, as paths inside the scan root. Filled while the restore output is read, read-only afterwards.</summary>
    private void RecordRestorePackageFolders(string filePath, JsonElement root)
    {
        var assetsDirectory = Path.GetDirectoryName(filePath);
        foreach (var entry in NuGetRestoreCache.ReadPackageFolderEntries(root))
        {
            var full = Path.IsPathFullyQualified(entry)
                ? entry
                : Path.Combine(assetsDirectory ?? _root, entry);
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (fullPath.StartsWith(_root + Path.DirectorySeparatorChar, SafeFileRead.PathComparison))
            {
                // NuGet writes each packageFolders key with a trailing separator; trim it, or
                // every prefix test against the folder would ask for a doubled one.
                _restorePackageFolders.Add(Path.TrimEndingDirectorySeparator(fullPath));
            }
        }
    }

    /// <summary>
    ///     The package repository folder a path sits under and the package and version it names, the
    ///     restore output's declared folders first and the <c>packages</c> folder of a packages.config
    ///     repository second. Pure in the path and the declared folders, so the per-path memo is a
    ///     cache of one answer whichever thread computes it.
    /// </summary>
    private (string Folder, string Name, string Version)? PhysicalPackageFolderOf(string path)
    {
        var full = Path.IsPathFullyQualified(path) ? path : Path.Combine(_root, path);
        foreach (var folder in _restorePackageFolders)
        {
            if (RemainderAfter(full, folder) is { } remainder && PackageFolderIdOf(remainder) is { } declared)
            {
                return (Path.Join(folder, PrefixThroughSegments(remainder, declared.Folders)), declared.Name, declared.Version);
            }
        }

        var segments = full.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        // The folder must reach the scan root from inside it, or end at the root itself (the
        // root is the package folder, or sits inside it at its id or version segment): an
        // application that lives below a packages-shaped path above the root
        // (`packages/team/1.0/app`) is not that folder's package, however its path reads. A
        // root inside the package's own content folders (`.../<version>/lib`) still asks
        // about that package, as it did before the root bound existed.
        var rootSegments = _root.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Length;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index].Equals("packages", StringComparison.OrdinalIgnoreCase) &&
                PackageFolderIdOf(string.Join('/', segments[(index + 1)..])) is { } physical &&
                (index + 1 + physical.Folders >= rootSegments ||
                 (index + 1 + physical.Folders < segments.Length && IsPackageContentSegment(segments[index + 1 + physical.Folders]))))
            {
                return (PrefixThroughSegments(full, index + 1 + physical.Folders), physical.Name, physical.Version);
            }
        }

        return null;
    }

    /// <summary>
    ///     The part of <paramref name="path" /> that ends at the end of its
    ///     <paramref name="segmentCount" />-th non-empty segment, trailing separators trimmed, so a
    ///     package's own folder keeps the separators of the path it was cut out of. Segments split
    ///     on both separators, as <see cref="PhysicalPackageFolderOf" /> splits.
    /// </summary>
    private static string PrefixThroughSegments(string path, int segmentCount)
    {
        var offset = 0;
        var seen = 0;
        while (offset < path.Length && seen < segmentCount)
        {
            while (offset < path.Length && path[offset] is '/' or '\\')
            {
                offset++;
            }

            var start = offset;
            while (offset < path.Length && path[offset] is not ('/' or '\\'))
            {
                offset++;
            }

            if (offset > start)
            {
                seen++;
            }
        }

        while (offset > 0 && path[offset - 1] is '/' or '\\')
        {
            offset--;
        }

        return path[..offset];
    }

    /// <summary>
    ///     The part of <paramref name="path" /> below <paramref name="folder" />, or null when
    ///     the path is not under it. The folder may end in a separator; the answer never does.
    /// </summary>
    private static string? RemainderAfter(string path, string folder)
    {
        var trimmed = folder.AsSpan().TrimEnd((ReadOnlySpan<char>)[Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (path.Length <= trimmed.Length || !path.StartsWith(trimmed, SafeFileRead.PathComparison))
        {
            return null;
        }

        var next = path[trimmed.Length];
        return next != Path.DirectorySeparatorChar && next != '/' ? null : path[(trimmed.Length + 1)..];
    }

    /// <summary>
    ///     The package and version the content directly under a repository folder belongs to and
    ///     how many folders spell them: <c>&lt;id&gt;.&lt;version&gt;</c> is the packages.config
    ///     restore's one-folder layout, split by <see cref="SplitIdVersionFolder" />, and a folder
    ///     whose whole name is a version is a v3 restore's <c>&lt;lowercased id&gt;/&lt;version&gt;</c>
    ///     pair. The count says where the package's own folder ends, so a caller can compare that
    ///     folder against the scan root.
    /// </summary>
    private static (string Name, string Version, int Folders)? PackageFolderIdOf(string remainder)
    {
        var segments = remainder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return null;
        }

        if (SplitIdVersionFolder(segments[0]) is { } split)
        {
            return (split.Name, split.Version, 1);
        }

        return segments.Length >= 3 && PackageFolderVersionRegex().IsMatch(segments[1]) ? (segments[0], segments[1], 2) : null;
    }

    /// <summary>
    ///     The package and version a folder name spells as <c>&lt;id&gt;.&lt;version&gt;</c>:
    ///     split at the first dot whose remainder is a version (<c>AWSSDK.S3.3.7.0</c> is
    ///     AWSSDK.S3 3.7.0). Null when no dot splits it so.
    /// </summary>
    private static (string Name, string Version)? SplitIdVersionFolder(string folder)
    {
        for (var dot = folder.IndexOf('.', StringComparison.Ordinal); dot > 0; dot = folder.IndexOf('.', dot + 1))
        {
            if (PackageFolderVersionRegex().IsMatch(folder.AsSpan(dot + 1)))
            {
                return (folder[..dot], folder[(dot + 1)..]);
            }
        }

        return null;
    }

    /// <summary>
    ///     Candidates are spans into the caller's strings and probe the tables through their span
    ///     lookups: <see cref="Resolve" /> runs for every method, call, node and edge, and a
    ///     substring per probe was most of its allocation. An empty span is no candidate. The
    ///     record's project answers first, then the whole tree.
    /// </summary>
    private bool TryResolveAssembly(PackageTables? project, ReadOnlySpan<char> candidate, out string? purl)
    {
        purl = null;
        if (candidate.IsEmpty)
        {
            return false;
        }

        if (project is not null && project.TryGetAssembly(candidate, out purl))
        {
            return true;
        }

        // A project whose package closure is known does not use what it lacks: the tree's
        // answer would be another project's package (issue #82). An assembly it references by
        // file is the exception: the closure does not list it.
        return (project is not { HasPackageClosure: true } || project.IsDirectReference(candidate)) && _tree.TryGetAssembly(candidate, out purl);
    }

    /// <summary>The longest package or packaged-assembly name <paramref name="name" /> equals or continues with a dot.</summary>
    private bool TryResolveQualified(PackageTables? project, string? name, ref string? firstNormalized, out string? purl)
    {
        purl = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var normalized = NormalizeSymbol(name);
        firstNormalized ??= normalized;
        // The tree answers only for a record without a closed project, or for a name the closed
        // project references by file (see TryResolveAssembly).
        var closed = project is { HasPackageClosure: true };
        for (var end = normalized.Length; end > 0; end = normalized.LastIndexOf('.', end - 1))
        {
            var prefix = normalized.AsSpan(0, end);
            if (project is not null && project.TryGetPrefix(prefix, out purl) || (!closed || project!.IsDirectReference(prefix)) && _tree.TryGetPrefix(prefix, out purl))
            {
                return true;
            }
        }

        return false;
    }

    private KeptReferences? _kept;

    /// <summary>
    ///     Records the references the source compilations kept (<see cref="KeptReferences" />), so
    ///     <see cref="IsFrameworkBound" /> can tell a call that bound the framework's copy from
    ///     one that bound the tree's. Called while the references are built, before any record
    ///     resolves: resolution only reads the registry.
    /// </summary>
    internal void RegisterKeptReferences(IEnumerable<CompilationReferenceSet> sets) => Register(KeptReferences.From(sets));

    /// <summary>Records one target family's references (its plan's moniker), so a record of that family's files is judged against them alone.</summary>
    internal void RegisterKeptReferences(CompilationReferenceSet set, string? family) => Register(KeptReferences.From([(family, set)]));

    /// <summary>Records a registry built elsewhere (the <c>methods</c> source stage builds one for its enrichment).</summary>
    internal void RegisterKeptReferences(KeptReferences kept) => Register(kept);

    private Dictionary<string, string>? _familyByFile;

    /// <summary>
    ///     Records which family (the plan's moniker) each source file compiles in, by full path.
    ///     Called once before any record resolves; the kept-reference checks then judge a record
    ///     against its own family's references.
    /// </summary>
    internal void RegisterFamilyHomes(IEnumerable<KeyValuePair<string, string?>> homes)
    {
        var map = new Dictionary<string, string>(SafeFileRead.PathComparer);
        foreach (var (file, family) in homes)
        {
            if (family is not null)
            {
                map[file] = family;
            }
        }

        lock (this)
        {
            _familyByFile = map.Count == 0 ? null : map;
        }
    }

    /// <summary>The family a record's file compiles in; null when the tree has one family or the file is not a source file of the plan.</summary>
    private string? FamilyOf(string? location)
    {
        if (_familyByFile is not { } map || string.IsNullOrEmpty(location))
        {
            return null;
        }

        try
        {
            var full = Path.IsPathFullyQualified(location) ? location : Path.Combine(_root, location);
            return map.TryGetValue(full, out var family) || map.TryGetValue(Path.GetFullPath(full), out family) ? family : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Records tree files by simple name and path, each with the version its file holds (a test hook; see <see cref="RegisterKeptReferences" />).</summary>
    internal void RegisterTreeBindings(IEnumerable<(string Name, string Path)> bindings) => Register(KeptReferences.FromTreeFiles(bindings));

    private void Register(KeptReferences kept)
    {
        lock (this)
        {
            _kept = _kept is null ? kept : _kept.Merge(kept);
        }
    }

    /// <summary>
    ///     Whether a record's bound assembly is one the compilations did not keep from the tree,
    ///     by name and version, so it bound a framework reference (issue #148): the decision
    ///     <c>methods</c> makes for its source records, shared with the data-flow passes. False
    ///     when no compilation registered its references (an assembly-only run) or the record
    ///     names no assembly.
    /// </summary>
    internal bool IsFrameworkBound(string? assembly, string? module, string? location = null) => _kept?.IsFrameworkBound(assembly, module, FamilyOf(location)) ?? false;

    /// <summary>
    ///     Whether an IL callee bound the framework's copy of its assembly because no tree copy
    ///     of the name was kept, and the callee's simple assembly name when it did. The callee's
    ///     own AssemblyRef version is deliberately dropped: it is what the dependency was
    ///     compiled against, and the app unifies it to the framework copy, so
    ///     <see cref="Resolve" /> judges the restored asset by the version of the reference the
    ///     compilations kept for the name, and refuses it when none was kept (issue #148).
    ///     False when a tree copy exists or nothing was registered.
    /// </summary>
    internal bool TryGetFrameworkBoundName(string? referencedAssembly, out string name)
    {
        name = string.Empty;
        var candidate = AssemblyCandidate(referencedAssembly);
        if (_kept is not { } kept || candidate.IsEmpty || kept.HasTreeCopy(candidate))
        {
            return false;
        }

        name = new string(candidate);
        return true;
    }

    /// <summary>The simple assembly name of a display name or file name, as a string (see <see cref="AssemblyCandidate" />).</summary>
    internal static string SimpleAssemblyName(string? candidate)
    {
        var name = AssemblyCandidate(candidate);
        return name.IsEmpty ? string.Empty : new string(name);
    }

    /// <summary>
    ///     An assembly display name (<c>Castle.Core, Version=5.1.1.0, ...</c>) or file name
    ///     (<c>Castle.Core.dll</c>) as the simple assembly name; empty when none is left. Only an
    ///     assembly file extension is dropped: the last segment of a dotted name is part of it.
    /// </summary>
    private static ReadOnlySpan<char> AssemblyCandidate(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return [];
        }

        var comma = candidate.IndexOf(',', StringComparison.Ordinal);
        var name = WithoutAssemblyExtension(Path.GetFileName((comma >= 0 ? candidate.AsSpan(0, comma) : candidate).Trim()));
        return name.IsWhiteSpace() ? [] : name;
    }

    /// <summary>The name without a trailing <c>.dll</c>, <c>.exe</c> or <c>.winmd</c>.</summary>
    private static ReadOnlySpan<char> WithoutAssemblyExtension(ReadOnlySpan<char> name) =>
        IsAssemblyFile(name) ? name[..name.LastIndexOf('.')] : name;

    private static bool IsAssemblyFile(ReadOnlySpan<char> name) =>
        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".winmd", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first <see cref="SystemPackagePrefixes" /> entry the name equals or continues with a dot.</summary>
    private static bool TryResolveSystemPurl(string qualifiedName, out string purl)
    {
        var best = int.MaxValue;
        purl = string.Empty;
        for (var end = qualifiedName.Length; end > 0; end = qualifiedName.LastIndexOf('.', end - 1))
        {
            if (end <= LongestSystemPrefix && SystemPackagesBySpan.TryGetValue(qualifiedName.AsSpan(0, end), out var entry) && entry.Order < best)
            {
                best = entry.Order;
                purl = entry.Purl;
            }
        }

        return best != int.MaxValue;
    }

    private void ReadProjectAssets(string filePath)
    {
        try
        {
            using var document = JsonDocument.Parse(SafeFileRead.TryReadAllText(filePath, out var filePathText) ? filePathText : throw new IOException($"could not read {filePath}"));
            RecordRestorePackageFolders(filePath, document.RootElement);
            if (!document.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // Restore output names the project it was restored for; it usually sits in that
            // project's obj/, but an artifacts layout moves it out of the project directory.
            var projectPath = document.RootElement.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object &&
                              project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object &&
                              restore.TryGetProperty("projectPath", out var projectPathElement) && projectPathElement.ValueKind == JsonValueKind.String
                ? projectPathElement.GetString()
                : null;
            var tables = TablesForSource(filePath, projectPath);
            if (tables != _outsideProjects && Path.GetDirectoryName(filePath) is { } assetsDirectory)
            {
                _tablesByAssetsDirectory.TryAdd(assetsDirectory, tables);
            }

            MarkPackageClosure(tables);

            var packagePurls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var libraryPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in libraries.EnumerateObject())
            {
                var parts = library.Name.Split('/', 2);
                if (parts.Length != 2)
                {
                    continue;
                }

                var type = library.Value.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                if (!string.Equals(type, "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var purl = BuildNuGetPurl(parts[0], parts[1]);
                packagePurls[library.Name] = purl;
                if (library.Value.TryGetProperty("path", out var libraryPath) && libraryPath.ValueKind == JsonValueKind.String && libraryPath.GetString() is { Length: > 0 } relativePath)
                {
                    libraryPaths[library.Name] = relativePath;
                }

                AddPackage(tables, parts[0], parts[1], "project.assets.json", purl, "medium");
            }

            if (!document.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // One target's assets: the one the project's representative target framework
            // selects, the same choice the source analysis makes for a multi-target project
            // (issue #148). Merging every target's assets credited a package with what only
            // another target restores. With no readable choice every target is read, as before.
            var packageFolders = NuGetRestoreCache.ReadPackageFolderEntries(document.RootElement);
            var selected = SelectRestoreTarget(document.RootElement, targets);
            foreach (var target in targets.EnumerateObject())
            {
                if (selected is not null && !string.Equals(selected, target.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var sharedFrameworks = SharedFrameworksOf(document.RootElement, target.Name);

                foreach (var library in target.Value.EnumerateObject())
                {
                    if (!packagePurls.TryGetValue(library.Name, out var purl))
                    {
                        continue;
                    }

                    libraryPaths.TryGetValue(library.Name, out var relativePath);
                    AddAssets(tables, library.Value, "compile", purl, relativePath, packageFolders, target.Name, sharedFrameworks);
                    AddAssets(tables, library.Value, "runtime", purl, relativePath, packageFolders, target.Name, sharedFrameworks);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>
    ///     The name of the <c>targets</c> entry the project's representative target framework
    ///     selects (<see cref="FrameworkPreprocessorDefines.TrySelectRepresentative" /> over the project's
    ///     own frameworks, so the choice is the guard decision's), the RID-specific entry of it
    ///     when only that exists; null when the file names no framework that parses.
    /// </summary>
    private static string? SelectRestoreTarget(JsonElement root, JsonElement targets)
    {
        var frameworks = new List<string>();
        if (root.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object
            && project.TryGetProperty("frameworks", out var projectFrameworks) && projectFrameworks.ValueKind == JsonValueKind.Object)
        {
            frameworks.AddRange(projectFrameworks.EnumerateObject().Select(framework => framework.Name));
        }

        if (frameworks.Count == 0)
        {
            frameworks.AddRange(targets.EnumerateObject().Select(target => target.Name));
        }

        if (!FrameworkPreprocessorDefines.TrySelectRepresentative(frameworks, out var representative))
        {
            return null;
        }

        // The targets key and the project's framework name are one framework in two spellings in
        // older and platform-specific restores (netcoreapp3.1 beside .NETCoreApp,Version=v3.1;
        // net8.0-windows beside net8.0-windows7.0), so both are compared canonically.
        var wanted = CanonicalTarget(representative);
        string? ridSpecific = null;
        foreach (var target in targets.EnumerateObject())
        {
            var key = target.Name;
            var slash = key.IndexOf('/', StringComparison.Ordinal);
            var canonical = CanonicalTarget(slash >= 0 ? key[..slash] : key);
            if (string.Equals(canonical, wanted, StringComparison.Ordinal))
            {
                if (slash < 0)
                {
                    return target.Name;
                }

                ridSpecific ??= target.Name;
            }
        }

        return ridSpecific;
    }

    /// <summary>
    ///     A framework name in one spelling for comparison: the long form (<c>.NETCoreApp,Version=v8.0</c>,
    ///     <c>.NETFramework,Version=v4.6.2</c>, <c>.NETStandard,Version=v2.0</c>) as its short
    ///     folder name, and a platform's version dropped (<c>net8.0-windows7.0</c> is
    ///     <c>net8.0-windows</c>), lower-cased.
    /// </summary>
    private static string CanonicalTarget(string name)
    {
        var value = name.Trim();
        var at = value.IndexOf(",Version=v", StringComparison.OrdinalIgnoreCase);
        if (at > 0)
        {
            var family = value[..at];
            var version = value[(at + ",Version=v".Length)..];
            var dash = version.IndexOf(',', StringComparison.Ordinal);
            if (dash >= 0)
            {
                version = version[..dash];
            }

            value = family.ToLowerInvariant() switch
            {
                ".netcoreapp" => (Version.TryParse(version, out var core) && core.Major >= 5 ? "net" : "netcoreapp") + version,
                ".netframework" => "net" + version.Replace(".", string.Empty, StringComparison.Ordinal),
                ".netstandard" => "netstandard" + version,
                _ => value,
            };
        }

        var platform = value.IndexOf('-', StringComparison.Ordinal);
        if (platform > 0)
        {
            value = value[..(platform + 1)] + value[(platform + 1)..].TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.');
        }

        return value.ToLowerInvariant();
    }

    private void ReadDepsJson(string filePath)
    {
        try
        {
            using var document = JsonDocument.Parse(SafeFileRead.TryReadAllText(filePath, out var filePathText) ? filePathText : throw new IOException($"could not read {filePath}"));
            if (!document.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var tables = TablesForSource(filePath);
            if (tables == _outsideProjects && ArtifactsRestoreDirectory(filePath) is { } restoreDirectory && _tablesByAssetsDirectory.TryGetValue(restoreDirectory, out var restored))
            {
                tables = restored;
            }

            MarkPackageClosure(tables);

            var packagePurls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in libraries.EnumerateObject())
            {
                var parts = library.Name.Split('/', 2);
                if (parts.Length != 2 || library.Value.ValueKind != JsonValueKind.Object)
                {
                    // A malformed entry (its value not an object) names nothing; the resolver
                    // is best-effort and a hostile or hand-written deps file must not end the
                    // analysis (JsonElement's type errors are InvalidOperationException, not
                    // JsonException, so they evade the parse-time catch).
                    continue;
                }

                var type = library.Value.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                if (!string.Equals(type, "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var purl = BuildNuGetPurl(parts[0], parts[1]);
                packagePurls[library.Name] = purl;
                AddPackage(tables, parts[0], parts[1], "*.deps.json", purl, "medium");
            }

            if (!document.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var target in targets.EnumerateObject())
            {
                foreach (var library in target.Value.EnumerateObject())
                {
                    if (!packagePurls.TryGetValue(library.Name, out var purl))
                    {
                        continue;
                    }

                    AddAssets(tables, library.Value, "runtime", purl, null, null, target.Name);
                    AddAssets(tables, library.Value, "compile", purl, null, null, target.Name);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>
    ///     NuGet lock file (packages.lock.json), the most reproducible source. Version comes
    ///     from the per-framework "resolved" pin.
    /// </summary>
    private void ReadPackagesLockJson(string filePath)
    {
        try
        {
            using var document = JsonDocument.Parse(SafeFileRead.TryReadAllText(filePath, out var filePathText) ? filePathText : throw new IOException($"could not read {filePath}"));
            if (!document.RootElement.TryGetProperty("dependencies", out var frameworks) || frameworks.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var tables = TablesForSource(filePath);
            MarkPackageClosure(tables);
            var count = 0;
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (framework.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var package in framework.Value.EnumerateObject())
                {
                    var version = package.Value.TryGetProperty("resolved", out var resolved) ? resolved.GetString() : null;
                    if (string.IsNullOrWhiteSpace(version))
                    {
                        continue;
                    }

                    AddPackage(tables, package.Name, version!, "packages.lock.json", BuildNuGetPurl(package.Name, version!), "high");
                    count++;
                }
            }

            if (count > 0)
            {
                Diagnostics.Add($"Resolved {count} package purl(s) from lock file {Path.GetFileName(Path.GetDirectoryName(filePath))}/{Path.GetFileName(filePath)}.");
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>Paket lock file, `NUGET` section lines like `Newtonsoft.Json (13.0.3)`.</summary>
    private void ReadPaketLock(string filePath)
    {
        try
        {
            var count = 0;
            var inNugetSection = false;
            foreach (var line in SafeFileRead.TryReadAllLines(filePath) ?? [])
            {
                if (line.Length == 0 || line[0] != ' ')
                {
                    inNugetSection = line.TrimEnd().Equals("NUGET", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inNugetSection)
                {
                    continue;
                }

                var match = PaketPackageLineRegex().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var name = match.Groups["name"].Value;
                var version = match.Groups["version"].Value;
                if (string.IsNullOrWhiteSpace(version))
                {
                    continue;
                }

                // A paket.lock pins the whole solution, not one project.
                AddPackage(_outsideProjects, name, version, "paket.lock", BuildNuGetPurl(name, version), "high");
                count++;
            }

            if (count > 0)
            {
                Diagnostics.Add($"Resolved {count} package purl(s) from paket.lock {Path.GetFileName(filePath)}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>Legacy packages.config, direct id/version pairs.</summary>
    private void ReadPackagesConfig(string filePath)
    {
        try
        {
            var document = SafeFileRead.TryReadAllText(filePath, out var filePathText) ? XDocument.Parse(filePathText) : throw new IOException($"could not read {filePath}");
            var tables = TablesForSource(filePath);
            if (document.Root?.Name.LocalName == "packages")
            {
                MarkPackageClosure(tables);
            }

            var count = 0;
            foreach (var package in document.Descendants("package"))
            {
                var name = package.Attribute("id")?.Value;
                var version = package.Attribute("version")?.Value;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
                {
                    continue;
                }

                AddPackage(tables, name!, version!, "packages.config", BuildNuGetPurl(name!, version!), "high");
                count++;
            }

            if (count > 0)
            {
                Diagnostics.Add($"Resolved {count} package purl(s) from packages.config {Path.GetFileName(filePath)}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>
    ///     Direct &lt;PackageReference&gt; parsing for unrestored trees. Lowest confidence:
    ///     versions may be absent (floating) or overridden by a lock file that is read first.
    /// </summary>
    private void ReadProjectReferences(string filePath)
    {
        try
        {
            var document = SafeFileRead.TryReadAllText(filePath, out var filePathText) ? XDocument.Parse(filePathText) : throw new IOException($"could not read {filePath}");
            var tables = TablesForSource(filePath);
            var count = 0;
            foreach (var reference in document.Descendants("PackageReference"))
            {
                var name = reference.Attribute("Include")?.Value ?? reference.Attribute("Update")?.Value;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                // Only a literal version names one: an MSBuild property (`$(MoqVersion)`), a range
                // (`[4.0,5.0)`) or a float (`4.*`) does not, so it gives a versionless purl rather
                // than one carrying the expression.
                var version = reference.Attribute("Version")?.Value;
                if (version is not null && version.AsSpan().IndexOfAny("$[](),*") >= 0)
                {
                    version = null;
                }

                var purl = string.IsNullOrWhiteSpace(version) ? $"pkg:nuget/{EscapePurl(name!)}" : BuildNuGetPurl(name!, version!);
                AddPackage(tables, name!, version ?? string.Empty, Path.GetExtension(filePath).TrimStart('.'), purl, string.IsNullOrWhiteSpace(version) ? "low" : "medium");
                count++;
            }

            count += ReadFileReferences(document, tables);
            if (count > 0)
            {
                Diagnostics.Add($"Resolved {count} package purl(s) from project references in {Path.GetFileName(filePath)}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Resolver is best-effort and should never fail analysis.
        }
    }

    /// <summary>
    ///     A project's <c>&lt;Reference&gt;</c> items that name a file - a hint path, or a path as
    ///     the item itself - and so reach the compiler outside the package closure. A file in a
    ///     <c>packages.config</c> repository folder (<c>packages/Newtonsoft.Json.13.0.3/lib/...</c>)
    ///     names its package and version exactly; any other file (a checked-in or vendored DLL) is
    ///     recorded as a direct reference, which keeps the tree-wide fallback for its name in a
    ///     project whose closure is known (issue #82 must not drop its purl). A reference with
    ///     no file - <c>System.Net.Http</c> in a legacy project - is the framework's, and the
    ///     framework's reference assemblies are not a package either.
    /// </summary>
    /// <returns>How many package purls the hint paths named.</returns>
    private int ReadFileReferences(XDocument document, PackageTables tables)
    {
        var count = 0;
        // By local name: a legacy project file puts every element in the MSBuild namespace.
        foreach (var reference in document.Descendants().Where(element => element.Name.LocalName == "Reference"))
        {
            var include = reference.Attribute("Include")?.Value.Trim();
            var hintPath = (reference.Attribute("HintPath")?.Value ?? reference.Elements().FirstOrDefault(element => element.Name.LocalName == "HintPath")?.Value)?.Trim();
            var includeIsFile = include is not null && IsAssemblyFile(include);
            var file = !string.IsNullOrEmpty(hintPath) ? hintPath : includeIsFile ? include : null;
            if (string.IsNullOrEmpty(file) || IsFrameworkReferenceAssemblyPath(file))
            {
                continue;
            }

            // The assembly's simple name: the item's identity (`Serilog, Version=2.0.0.0, ...`),
            // else the file's name.
            var name = !string.IsNullOrEmpty(include) && !includeIsFile ? include.Split(',', 2)[0].Trim() : WithoutAssemblyExtension(Path.GetFileName(file.Replace('\\', '/').AsSpan())).ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (PackageFolderOf(file) is var (packageName, version))
            {
                var purl = BuildNuGetPurl(packageName, version);
                AddPackage(tables, packageName, version, "HintPath", purl, "medium");
                _tree.AddAssembly(name, purl);
                tables.AddAssembly(name, purl);
                count++;
            }
            else
            {
                tables.AddDirectReference(name, file);
            }
        }

        return count;
    }

    /// <summary>
    ///     The file references whose hint-path file is absent from the tree: a legacy project
    ///     naming a package assembly under an unrestored <c>packages/</c> folder, by simple
    ///     assembly name and the hint path as written. Only hint paths resolving inside
    ///     <paramref name="root" /> are judged — the check must not probe outside the scan.
    ///     Such a project still states the package and version its calls belong to
    ///     (<see cref="ReadFileReferences" />), but it has no assembly to bind against; a
    ///     sibling project's restore output of the same simple name is that assembly
    ///     (issue #181), which is what the partition's cross-family offers lend it.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<(string SimpleName, string HintPath, string ProjectDirectory)>> MissingHintPathCache = new(SafeFileRead.PathComparer);

    /// <summary>Forgets every per-root missing-hint-path decision (see <see cref="TargetFrameworkDetection.ResetCaches" />).</summary>
    internal static void ResetMissingHintPathCache() => MissingHintPathCache.Clear();

    internal static IReadOnlyList<(string SimpleName, string HintPath, string ProjectDirectory)> MissingHintPathReferences(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return [];
        }

        string cacheKey;
        try
        {
            cacheKey = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return [];
        }

        return MissingHintPathCache.GetOrAdd(cacheKey, static key => ComputeMissingHintPathReferences(key));
    }

    private static IReadOnlyList<(string SimpleName, string HintPath, string ProjectDirectory)> ComputeMissingHintPathReferences(string root)
    {

        var missing = new List<(string SimpleName, string HintPath, string ProjectDirectory)>();
        var seen = new HashSet<(string, string)>();
        string rootFull;
        try
        {
            rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return missing;
        }

        // The project files themselves, not the TFM detection over them: an old-style
        // project's TargetFrameworkVersion is not a TargetFramework, and it is exactly the
        // old-style projects that name packages by hint path.
        foreach (var projectFile in new[] { ".csproj", ".vbproj", ".fsproj" }
                     .SelectMany(extension => SafeFileRead.EnumerateTreeFiles(rootFull, "*" + extension)
                         .Where(file => !MsBuildImports.IsUnderBuildDirectory(rootFull, file))))
        {
                XDocument document;
                try
                {
                    using var stream = SafeFileRead.OpenRead(projectFile);
                    document = XDocument.Load(stream);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException)
                {
                    continue;
                }

                var projectDirectory = Path.GetDirectoryName(projectFile) ?? root;
                foreach (var reference in document.Descendants().Where(element => element.Name.LocalName == "Reference"))
                {
                    var include = reference.Attribute("Include")?.Value.Trim();
                    var hintPath = (reference.Attribute("HintPath")?.Value ?? reference.Elements().FirstOrDefault(element => element.Name.LocalName == "HintPath")?.Value)?.Trim();
                    var includeIsFile = include is not null && IsAssemblyFile(include);
                    var file = !string.IsNullOrEmpty(hintPath) ? hintPath : includeIsFile ? include : null;
                    // An unevaluated MSBuild property ($(PackagesDir)) cannot be judged
                    // missing: the file may well be there once the build evaluates it.
                    if (string.IsNullOrEmpty(file) || file.Contains('$') || IsFrameworkReferenceAssemblyPath(file))
                    {
                        continue;
                    }

                    var resolved = Path.GetFullPath(Path.Combine(projectDirectory, file.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar)));
                    if (!resolved.StartsWith(rootFull + Path.DirectorySeparatorChar, SafeFileRead.PathComparison) &&
                        !string.Equals(resolved, rootFull, SafeFileRead.PathComparison))
                    {
                        continue;
                    }

                    if (File.Exists(resolved))
                    {
                        continue;
                    }

                    var name = !string.IsNullOrEmpty(include) && !includeIsFile
                        ? include.Split(',', 2)[0].Trim()
                        : WithoutAssemblyExtension(Path.GetFileName(file.Replace('\\', '/').AsSpan())).ToString();
                    if (!string.IsNullOrWhiteSpace(name) && seen.Add((name, file)))
                    {
                        missing.Add((name, file, projectDirectory));
                    }
                }
        }

        return missing;
    }

    /// <summary>A hint path into the .NET Framework reference assemblies (<c>Reference Assemblies/Microsoft/Framework</c>).</summary>
    private static bool IsFrameworkReferenceAssemblyPath(string path) =>
        path.Contains("Reference Assemblies", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The package and version a file in a <c>packages.config</c> repository folder belongs to:
    ///     the folder above its <c>lib</c>, <c>ref</c> or <c>runtimes</c> directory, split by
    ///     <see cref="SplitIdVersionFolder" /> (<c>AWSSDK.S3.3.7.0</c> is AWSSDK.S3 3.7.0). A
    ///     folder whose whole name is a version is the v3 layout's <c>&lt;version&gt;</c>, so its
    ///     id is the folder above it (<c>clock/1.0.0/lib/</c> is clock 1.0.0, not a package 1).
    /// </summary>
    private static (string Name, string Version)? PackageFolderOf(string path)
    {
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var index = 1; index < segments.Length - 1; index++)
        {
            if (!segments[index].Equals("lib", StringComparison.OrdinalIgnoreCase) && !segments[index].Equals("ref", StringComparison.OrdinalIgnoreCase) && !segments[index].Equals("runtimes", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var folder = segments[index - 1];
            if (PackageFolderVersionRegex().IsMatch(folder))
            {
                if (index >= 2)
                {
                    return (segments[index - 2], folder);
                }

                continue;
            }

            if (SplitIdVersionFolder(folder) is { } split)
            {
                return split;
            }
        }

        return null;
    }

    private void AddAssets(PackageTables tables, JsonElement libraryElement, string propertyName, string purl, string? libraryPath, IReadOnlyList<string>? packageFolders, string targetName, IReadOnlyCollection<string>? sharedFrameworks = null)
    {
        if (!libraryElement.TryGetProperty(propertyName, out var assets) || assets.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var asset in assets.EnumerateObject())
        {
            // Assemblies only: an asset list also holds the `_._` placeholder and XML docs.
            var fileName = Path.GetFileName(asset.Name.Replace('/', Path.DirectorySeparatorChar).AsSpan());
            if (!IsAssemblyFile(fileName))
            {
                continue;
            }

            var assemblyName = WithoutAssemblyExtension(fileName).ToString();
            if (!string.IsNullOrWhiteSpace(assemblyName))
            {
                var version = AssetVersionOf(asset, libraryPath, packageFolders, purl, targetName, sharedFrameworks);
                _tree.AddAssembly(assemblyName, purl, version);
                tables.AddAssembly(assemblyName, purl, version);
            }
        }
    }

    /// <summary>
    ///     How an asset's assembly version is known: the <c>assemblyVersion</c> a deps.json
    ///     runtime entry carries, else the metadata of the file the restore output names in the
    ///     package folders (read on first use). When neither is available - a tree restored in a
    ///     container or on another machine, whose packages are not in this machine's cache - the
    ///     target framework decides (issue #148): a package its <c>PackageOverrides.txt</c> lists
    ///     at this version or higher is superseded and its asset is the version 0.0.0.0, which
    ///     loses to every bound copy; a target with no list to ask (no pack of that major, a
    ///     .NET Framework or .NET Standard target) gives the same, because nothing shows the asset
    ///     beat the framework copy. Only a package the framework does not supersede stays unknown,
    ///     which keeps the asset as the evidence. The answer then never depends on the cache of
    ///     the machine that scans.
    /// </summary>
    private Lazy<Version?> AssetVersionOf(JsonProperty asset, string? libraryPath, IReadOnlyList<string>? packageFolders, string purl, string targetName, IReadOnlyCollection<string>? sharedFrameworks)
    {
        if (asset.Value.ValueKind == JsonValueKind.Object && asset.Value.TryGetProperty("assemblyVersion", out var declared) && declared.ValueKind == JsonValueKind.String
            && Version.TryParse(declared.GetString(), out var declaredVersion))
        {
            return new Lazy<Version?>(declaredVersion);
        }

        var root = _root;
        var assetName = asset.Name;
        return new Lazy<Version?>(() =>
        {
            if (libraryPath is not null && packageFolders is { Count: > 0 } && !string.IsNullOrEmpty(root)
                && NuGetRestoreCache.ReadAssetAssemblyVersion(root, packageFolders, libraryPath, assetName) is { } read)
            {
                return read;
            }

            return SupersededByFramework(purl, targetName, sharedFrameworks) ? new Version(0, 0, 0, 0) : null;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    ///     The shared frameworks a restored project uses for one target: the names under
    ///     <c>project.frameworks.&lt;tfm&gt;.frameworkReferences</c> (restore writes the SDK's
    ///     implied ones too, Microsoft.AspNetCore.App for a Web project). Null when the file names none.
    /// </summary>
    private static List<string>? SharedFrameworksOf(JsonElement root, string targetName)
    {
        var slash = targetName.IndexOf('/', StringComparison.Ordinal);
        var key = slash >= 0 ? targetName[..slash] : targetName;
        if (!root.TryGetProperty("project", out var project) || project.ValueKind != JsonValueKind.Object
            || !project.TryGetProperty("frameworks", out var frameworks) || frameworks.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (!string.Equals(framework.Name, key, StringComparison.OrdinalIgnoreCase)
                && !(framework.Value.ValueKind == JsonValueKind.Object && framework.Value.TryGetProperty("targetAlias", out var alias) && string.Equals(alias.GetString(), key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (framework.Value.ValueKind == JsonValueKind.Object && framework.Value.TryGetProperty("frameworkReferences", out var references) && references.ValueKind == JsonValueKind.Object)
            {
                return references.EnumerateObject().Select(reference => reference.Name).ToList();
            }
        }

        return null;
    }

    /// <summary>Whether the target's framework supersedes the package of this purl, or cannot be asked (the asset then loses).</summary>
    private static bool SupersededByFramework(string purl, string targetName, IReadOnlyCollection<string>? sharedFrameworks)
    {
        const string Prefix = "pkg:nuget/";
        var at = purl.LastIndexOf('@');
        if (!purl.StartsWith(Prefix, StringComparison.Ordinal) || at <= Prefix.Length || FrameworkPackageOverrides.MajorOf(targetName) is not { } major)
        {
            return true;
        }

        return FrameworkPackageOverrides.Supersedes(major, Uri.UnescapeDataString(purl[Prefix.Length..at]), Uri.UnescapeDataString(purl[(at + 1)..]), sharedFrameworks) ?? true;
    }

    /// <summary>A project's tables have read its whole package closure; the tree-wide and outside-every-project tables never are one project's.</summary>
    private void MarkPackageClosure(PackageTables tables)
    {
        if (tables != _outsideProjects && tables != _tree)
        {
            tables.HasPackageClosure = true;
        }
    }

    private void AddPackage(PackageTables tables, string packageName, string version, string source, string purl, string confidence)
    {
        ResolutionFacts.Add(new PackageResolutionFact(packageName, version, purl, source, confidence, tables.Label));
        _tree.AddPackage(packageName, version, source, purl);
        tables.AddPackage(packageName, version, source, purl);
    }

    /// <summary>
    ///     The symbol without <c>global::</c>/<c>Global.</c> qualifiers and generic arity markers
    ///     (a backtick and the ASCII digits after it, as the <c>`[0-9]+</c> pattern this replaces
    ///     matched them). The input itself when there is nothing to strip, which is most symbols:
    ///     the regex pass cost more than the lookups it prepares.
    /// </summary>
    private static string NormalizeSymbol(string value)
    {
        var stripped = value.Replace("global::", string.Empty, StringComparison.Ordinal).Replace("Global.", string.Empty, StringComparison.Ordinal);
        var tick = stripped.IndexOf('`', StringComparison.Ordinal);
        if (tick < 0)
        {
            return stripped;
        }

        var builder = new StringBuilder(stripped.Length);
        builder.Append(stripped, 0, tick);
        for (var index = tick; index < stripped.Length;)
        {
            if (stripped[index] == '`' && index + 1 < stripped.Length && char.IsAsciiDigit(stripped[index + 1]))
            {
                index += 2;
                while (index < stripped.Length && char.IsAsciiDigit(stripped[index]))
                {
                    index++;
                }

                continue;
            }

            builder.Append(stripped[index++]);
        }

        return builder.ToString();
    }

    internal static string BuildNuGetPurl(string name, string version) => $"pkg:nuget/{EscapePurl(name)}@{EscapePurl(version)}";

    /// <summary>
    ///     The purl of a package a script directive names with an exact version, or null for
    ///     a floating (<c>*</c>, <c>1.*</c>), ranged (<c>[1.0,2.0)</c>) or MSBuild-property
    ///     version, which only a restore resolves.
    /// </summary>
    internal static string? DeclaredNuGetPurl(string name, string? version) =>
        version is { Length: > 0 } && ExactNuGetVersionRegex().IsMatch(version) ? BuildNuGetPurl(name, version) : null;

    [GeneratedRegex(@"^\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z][0-9A-Za-z.\-]*)?(?:\+[0-9A-Za-z.\-]+)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExactNuGetVersionRegex();

    private static string EscapePurl(string value) => Uri.EscapeDataString(value).Replace("%2E", ".", StringComparison.Ordinal).Replace("%2D", "-", StringComparison.Ordinal).Replace("%5F", "_", StringComparison.Ordinal);

    [GeneratedRegex(@"^\s+(?<name>[A-Za-z0-9_.\-]+)\s+\((?<version>[^)\s]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PaketPackageLineRegex();

    // A NuGet version as a packages.config folder name carries it: two to four numeric parts and
    // an optional prerelease label.
    [GeneratedRegex(@"^[0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z][0-9A-Za-z.\-]*)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageFolderVersionRegex();
}
