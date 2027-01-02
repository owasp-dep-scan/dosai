using System.Text.Json;
using Depscan.Infrastructure;
using Depscan.Projects;
using Depscan.References;

namespace Depscan.Assemblies;

/// <summary>
///     Tells the scanned application's own assemblies from the dependency assemblies a build copies
///     next to them (issue #78). The data-flow IL pass analyzes both, so flows through a package
///     stay in the graph, but a flow that never leaves dependency code is not a finding of the
///     application and is reported at a lower severity.
///     <para>
///         A build output names its own projects: the nearest <c>*.deps.json</c> at or above the
///         assembly's directory (within the scan root) lists the application's assemblies as
///         <c>project</c> libraries, and everything else in that output - packages, runtime packs,
///         <c>&lt;Reference&gt;</c> copies, tools a package drops in a subdirectory - is a dependency.
///         Without a <c>*.deps.json</c> (.NET Framework output, loose copies) an assembly is a
///         dependency only when the tree's restore metadata names a package that ships it, by whole
///         name, when a project of the tree references the file by path, or when it sits in a package
///         repository folder (issue #160), which names its package and version whatever the restore
///         tables say. An assembly the tree builds from
///         source is always the application's, and so is every assembly when the scan targets a
///         single file: the caller asked about that file. The package-folder rule stops at the
///         scan root the same way: a folder that is the root or sits above it is the package the
///         caller asked about, so its content is the application's, not a dependency's, and so
///         is every package under a root that holds nothing but package repository content.
///     </para>
///     <para>
///         The IL pass analyzes one file of each set of byte-identical copies (issue #83), and the
///         copies of one assembly are classified together, so the answer does not depend on which
///         copy was analyzed: the application's when any copy is (built from source, or a
///         <c>project</c> library of its output), else a dependency when any copy is named one by
///         its output or the restore metadata, else the application's (the default for a file
///         nothing names, unchanged).
///     </para>
/// </summary>
internal sealed class DependencyAssemblies
{
    private readonly string? _root;
    private readonly Lazy<PackageUrlResolver> _resolver;
    private readonly Dictionary<string, AssemblyEvidence> _evidenceByPath = new(SafeFileRead.PathComparer);
    // 0 not yet decided, 1 the root holds application code, 2 it holds package content only.
    private int _rootHoldsApplicationCode;
    private readonly Dictionary<string, BuildOutput?> _outputByDirectory = new(SafeFileRead.PathComparer);
    private readonly Dictionary<string, string[]> _copiesByAnalyzedPath = new(SafeFileRead.PathComparer);

    public DependencyAssemblies(string analysisPath, PackageUrlResolver resolver)
        : this(analysisPath, new Lazy<PackageUrlResolver>(resolver))
    {
    }

    /// <summary>
    ///     The restore metadata is read only when an assembly has no <c>*.deps.json</c> at or above
    ///     it, so a caller that never asks (<c>methods</c> on a tree of build outputs) never pays
    ///     for the whole-tree package scan.
    /// </summary>
    public DependencyAssemblies(string analysisPath, Lazy<PackageUrlResolver> resolver)
    {
        _resolver = resolver;
        if (Directory.Exists(analysisPath))
        {
            _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(analysisPath));
        }
    }

    /// <summary>
    ///     Classifies <paramref name="analyzedPath" /> together with the byte-identical
    ///     <paramref name="copies" /> the IL pass left out (see the class remarks).
    /// </summary>
    public void TreatAsOneAssembly(string analyzedPath, IEnumerable<string> copies)
    {
        if (_root is null || !TryGetFullPath(analyzedPath, out var analyzed))
        {
            return;
        }

        var fullCopies = new List<string>();
        foreach (var copy in copies)
        {
            if (TryGetFullPath(copy, out var fullCopy))
            {
                fullCopies.Add(fullCopy);
            }
        }

        _copiesByAnalyzedPath[analyzed] = [.. fullCopies];
        _evidenceByPath.Remove(analyzed);
    }

    /// <summary>Whether <paramref name="assemblyPath" /> is a dependency of the scanned application rather than its own code.</summary>
    public bool IsDependency(string assemblyPath) => EvidenceFor(assemblyPath) == AssemblyEvidence.Dependency;

    /// <summary>
    ///     What the tree's metadata says about <paramref name="assemblyPath" />: the one decision
    ///     both <c>methods</c> (<see cref="AssemblyScope" />) and the data-flow IL pass use.
    ///     <see cref="AssemblyEvidence.Unknown" /> means nothing in the tree names the assembly.
    /// </summary>
    public AssemblyEvidence EvidenceFor(string assemblyPath)
    {
        if (_root is null || string.IsNullOrWhiteSpace(assemblyPath) || !TryGetFullPath(assemblyPath, out var fullPath))
        {
            return AssemblyEvidence.Unknown;
        }

        if (!_evidenceByPath.TryGetValue(fullPath, out var evidence))
        {
            evidence = Classify(fullPath);
            if (_copiesByAnalyzedPath.TryGetValue(fullPath, out var copies))
            {
                foreach (var copy in copies)
                {
                    if (evidence == AssemblyEvidence.Application)
                    {
                        break;
                    }

                    var copyEvidence = Classify(copy);
                    evidence = copyEvidence == AssemblyEvidence.Unknown ? evidence : copyEvidence == AssemblyEvidence.Application ? AssemblyEvidence.Application : AssemblyEvidence.Dependency;
                }
            }

            _evidenceByPath[fullPath] = evidence;
        }

        return evidence;
    }

    private static bool TryGetFullPath(string path, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private AssemblyEvidence Classify(string fullPath)
    {
        // A file in a package repository folder is that package's own content (issue #160), its
        // tools included, and the folder decides over the name: the copy restored into
        // packages/<id>.<version>/ is the package's released build even when its simple name is
        // also a project's assembly name, and the project's own build output sits elsewhere.
        // A folder that is the scan root or sits above it is different: the caller pointed the
        // scan at that package, as a single-file scan points at one file, so its content is the
        // application the caller asked about and neither the folder nor a restore table of such
        // a tree names it a dependency. A root that holds nothing but package repository
        // content asks about those packages the same way (the repository folder itself, or one
        // package's folder of all its versions): no application exists under it that the
        // packages could be dependencies of. The root question is asked only for a file the
        // resolver places under a package folder: the rule it guards cannot apply to any other
        // file, and the walk the answer may start must not become part of every scan.
        var askedAboutThesePackages = _resolver.Value.ResolvePackageFolder(fullPath) is { } packageFolder &&
            (FolderIsTheScanRootOrSitsAboveIt(packageFolder) || !RootHoldsApplicationCode());
        if (!askedAboutThesePackages && _resolver.Value.ResolvePackageFolderAssembly(fullPath) is not null)
        {
            return AssemblyEvidence.Dependency;
        }

        if (TreeFrameworks.IsBuiltFromSource(_root!, fullPath))
        {
            return AssemblyEvidence.Application;
        }

        if (OutputFor(Path.GetDirectoryName(fullPath)) is { } output)
        {
            return output.IsProjectAssembly(fullPath) ? AssemblyEvidence.Application : AssemblyEvidence.Dependency;
        }

        if (!askedAboutThesePackages && _resolver.Value.ResolvePackagedAssembly(fullPath) is not null)
        {
            return AssemblyEvidence.Dependency;
        }

        return IsReferencedByPath(fullPath) ? AssemblyEvidence.Dependency : AssemblyEvidence.Unknown;
    }

    /// <summary>
    ///     Whether a project of the tree references this file by path (a <c>HintPath</c>), or the
    ///     file is the copy a build put into its <c>bin</c> directory. The caller has already ruled
    ///     out that the tree builds the assembly.
    /// </summary>
    private bool IsReferencedByPath(string fullPath)
    {
        var referenced = PackageUrlResolver.ReferencedAssemblyFiles(_root);
        return referenced.Contains(fullPath) ||
            (MsBuildImports.IsUnderBuildDirectory(_root!, fullPath) &&
                referenced.Any(file => string.Equals(Path.GetFileName(file), Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    ///     Whether anything under the scan root is application code rather than package
    ///     repository content: a source, template or restore-output file, or an
    ///     assembly outside every package folder (a project file alone does not count).
    ///     Memoized once, and asked only for a file the
    ///     resolver places under a package folder, so a tree without package folders never
    ///     walks and a tree with them walks once. Read and written on the same single thread as
    ///     <see cref="_evidenceByPath" />.
    /// </summary>
    private bool RootHoldsApplicationCode()
    {
        if (_rootHoldsApplicationCode == 0)
        {
            _rootHoldsApplicationCode = HoldsApplicationCode(_root!) ? 1 : 2;
        }

        return _rootHoldsApplicationCode == 1;
    }

    private bool HoldsApplicationCode(string root)
    {
        // The default pattern, so the walk shares the remembered (root, "*.*") pair with every
        // other reader of the tree instead of adding a pair of its own.
        foreach (var file in SafeFileRead.EnumerateTreeFiles(root))
        {
            // Package repository content is not application code even when a package ships
            // source of its own.
            if (_resolver.Value.ResolvePackageFolder(file) is not null)
            {
                continue;
            }

            var extension = Path.GetExtension(file);
            if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".vb", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".fs", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".razor", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".cshtml", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(Constants.AssemblyExtension, StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(Constants.ExeExtension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // A bare project file beside the packages is not application code either: with no
        // source under the root it answers no methods, and counting it made a repository
        // root holding only a project file scope every package out as a dependency in
        // silence. A project whose sources are in the tree is caught by the walk above.
        return false;
    }

    /// <summary>
    ///     Whether <paramref name="packageFolder" /> is the scan root or sits above it, so the
    ///     scan targets that package's own folder and the caller asked about its content.
    /// </summary>
    private bool FolderIsTheScanRootOrSitsAboveIt(string packageFolder) =>
        _root is not null &&
        (string.Equals(packageFolder, _root, SafeFileRead.PathComparison) ||
            (_root + Path.DirectorySeparatorChar).StartsWith(packageFolder + Path.DirectorySeparatorChar, SafeFileRead.PathComparison));

    /// <summary>The build output (a directory holding <c>*.deps.json</c>) at or above <paramref name="directory" /> within the scan root.</summary>
    private BuildOutput? OutputFor(string? directory)
    {
        if (directory is null || !IsWithinRoot(directory))
        {
            return null;
        }

        if (_outputByDirectory.TryGetValue(directory, out var cached))
        {
            return cached;
        }

        var output = BuildOutput.Read(directory) ?? (string.Equals(directory, _root, SafeFileRead.PathComparison) ? null : OutputFor(Path.GetDirectoryName(directory)));
        _outputByDirectory[directory] = output;
        return output;
    }

    private bool IsWithinRoot(string directory) =>
        string.Equals(directory, _root, SafeFileRead.PathComparison) ||
        directory.StartsWith(_root + Path.DirectorySeparatorChar, SafeFileRead.PathComparison);

    /// <summary>The project libraries the <c>*.deps.json</c> files of one output directory name.</summary>
    private sealed class BuildOutput
    {
        private readonly string _directory;
        private readonly HashSet<string> _projectAssets = new(SafeFileRead.PathComparer);
        private readonly HashSet<string> _projectNames = new(StringComparer.OrdinalIgnoreCase);

        private BuildOutput(string directory) => _directory = directory;

        public static BuildOutput? Read(string directory)
        {
            List<string> depsFiles;
            try
            {
                depsFiles = SafeFileRead.EnumerateTopLevelFilesSafe(directory, "*.deps.json").Order(StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }

            BuildOutput? output = null;
            foreach (var depsFile in depsFiles)
            {
                try
                {
                    using var document = JsonDocument.Parse(SafeFileRead.TryReadAllText(depsFile, out var depsText) ? depsText : throw new IOException($"could not read {depsFile}"));
                    if (!document.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    output ??= new BuildOutput(directory);
                    output.Add(document.RootElement, libraries);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // An unreadable deps file names nothing; the next one (or the restore
                    // metadata fallback) still decides.
                }
            }

            return output;
        }

        /// <summary>
        ///     A project library's runtime and satellite assets, relative to the output directory,
        ///     and its name: a build always writes the project's own assembly at the output root
        ///     under that name, even when <c>targets</c> lists no asset for it.
        /// </summary>
        private void Add(JsonElement root, JsonElement libraries)
        {
            var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in libraries.EnumerateObject())
            {
                if (library.Value.ValueKind == JsonValueKind.Object &&
                    library.Value.TryGetProperty("type", out var type) &&
                    string.Equals(type.GetString(), "project", StringComparison.OrdinalIgnoreCase))
                {
                    projects.Add(library.Name);
                    var slash = library.Name.IndexOf('/');
                    _projectNames.Add(slash > 0 ? library.Name[..slash] : library.Name);
                }
            }

            if (projects.Count == 0 || !root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var library in target.Value.EnumerateObject())
                {
                    if (!projects.Contains(library.Name) || library.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var assetKind in (ReadOnlySpan<string>)["runtime", "runtimeTargets", "resources"])
                    {
                        if (library.Value.TryGetProperty(assetKind, out var assets) && assets.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var asset in assets.EnumerateObject())
                            {
                                _projectAssets.Add(Normalize(asset.Name));
                            }
                        }
                    }
                }
            }
        }

        public bool IsProjectAssembly(string fullPath)
        {
            var relative = Normalize(Path.GetRelativePath(_directory, fullPath));
            return _projectAssets.Contains(relative) ||
                   !relative.Contains('/', StringComparison.Ordinal) && _projectNames.Contains(Path.GetFileNameWithoutExtension(relative));
        }

        private static string Normalize(string relativePath) => relativePath.Replace('\\', '/');
    }
}

/// <summary>What the scanned tree's metadata says about an assembly: named the application's, named a dependency, or nothing.</summary>
internal enum AssemblyEvidence
{
    Unknown,
    Application,
    Dependency
}
