using System.Collections.Immutable;
using System.Text.Json;
using System.Xml.Linq;
using Depscan.Infrastructure;
using Depscan.Projects;
using Microsoft.CodeAnalysis;
using System.Globalization;

namespace Depscan.References;

/// <summary>
///     Summary of one root's restore-output resolution, for diagnostics surfaces that report
///     why package references were (or were not) available to semantic binding.
/// </summary>
public sealed record NuGetRestoreSummary(int AssetsFiles, int ResolvedReferences);

/// <summary>
///     Locates package assemblies from NuGet restore output without a build.
///     <c>project.assets.json</c> names the same assemblies the compiler would reference:
///     <c>packageFolders</c> gives the global packages roots, <c>libraries</c> the package
///     install path, and each target's <c>compile</c> entries the DLL paths inside the
///     package. A restored tree therefore yields full-fidelity Roslyn binding even when no
///     <c>bin/</c> output exists, which is what keeps package reachability above the
///     dependency-only fallback for unbuilt checkouts.
///     The assets file is tree content, so a <c>packageFolders</c> entry is only followed when
///     it is an absolute, non-UNC local path under the scan root, or equals a packages folder
///     the analyst's machine configures (<c>NUGET_PACKAGES</c>, <c>NUGET_FALLBACK_PACKAGES</c>,
///     the default global folder, the user-level NuGet.Config); every other entry is skipped with a diagnostic
///     naming it, and the UNC refusal is a string-shape test that runs before any file system
///     probe.
///     Resolution is best-effort and never throws; per-root results are cached because the
///     four metadata-reference builders in one process scan the same tree.
/// </summary>
public static class NuGetRestoreCache
{
    private const int MaxAssetsFiles = 200;

    private sealed record RootResult(List<string> ReferencePaths, NuGetRestoreSummary Summary, List<string> Diagnostics, HashSet<string> LibraryDirectories);

    private static readonly Dictionary<string, RootResult> ResultsByRoot = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ResultsLock = new();

    /// <summary>Analyst-named trusted package folder roots for the current execution context (the --trust-package-folder option and tests).</summary>
    private static readonly AsyncLocal<string[]?> TrustedPackageFoldersOverride = new();

    /// <summary>
    ///     Package folders the caller configures for the current execution context and the
    ///     threads it starts, the way an operator's environment configures NUGET_PACKAGES: the
    ///     <c>--trust-package-folder</c> option writes here (through
    ///     <see cref="ApplyTrustedPackageFolders" />), and tests model an outside-tree cache
    ///     with it. Restores the previous roots on dispose.
    /// </summary>
    internal static IDisposable OverrideTrustedPackageFoldersForTesting(params string[] folders)
    {
        var previous = TrustedPackageFoldersOverride.Value;
        TrustedPackageFoldersOverride.Value = folders;
        return new RestorePrevious(() => TrustedPackageFoldersOverride.Value = previous);
    }

    private sealed class RestorePrevious(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    ///     Package assembly paths resolved from <c>project.assets.json</c> files under
    ///     <paramref name="root" />, skipping any file whose name already appears in
    ///     <paramref name="alreadyReferencedPaths" /> so cache references never duplicate
    ///     assemblies the caller found under the scanned path (build output) or in the
    ///     runtime (trusted platform assemblies, framework packs).
    /// </summary>
    public static IReadOnlyList<string> GetReferencePaths(string? root, IEnumerable<string>? alreadyReferencedPaths = null)
    {
        var result = ResolveRoot(root);
        if (alreadyReferencedPaths is null)
        {
            return result.ReferencePaths;
        }
        var knownNames = new HashSet<string>(alreadyReferencedPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFileName)
            .OfType<string>(), StringComparer.OrdinalIgnoreCase);
        return result.ReferencePaths
            .Where(path => !knownNames.Contains(Path.GetFileName(path)))
            .ToList();
    }

    /// <summary>
    ///     The package assemblies of each project's own <c>project.assets.json</c>, one entry per
    ///     assets file in path order, keyed by the project's directory (the folder holding
    ///     <c>obj</c>). <see cref="GetReferencePaths" /> merges every project into one list where
    ///     the first project to name an assembly claims it; a mixed tree compiles each target
    ///     family against its own projects' assemblies only (issue #146), so the net8.0 build of
    ///     a package one project restores never stands in for the netstandard2.0 build another
    ///     restores.
    /// </summary>
    internal static IReadOnlyList<(string ProjectDirectory, IReadOnlyList<string> Paths)> GetReferenceOffersByProject(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return [];
        }

        string canonicalRoot;
        try
        {
            canonicalRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return [];
        }

        lock (ResultsLock)
        {
            if (ProjectOffersByRoot.TryGetValue(canonicalRoot, out var cached))
            {
                return cached;
            }

            var offers = new List<(string, IReadOnlyList<string>)>();
            var trust = new PackageFolderTrust();
            var reportedRefusals = new HashSet<string>(StringComparer.Ordinal);
            var assetsFiles = 0;
            try
            {
                foreach (var assetsFile in SafeFileRead.EnumerateTreeFiles(canonicalRoot, "project.assets.json"))
                {
                    if (assetsFiles >= MaxAssetsFiles)
                    {
                        break;
                    }

                    if (PathSegments.IsUnderNodeModules(canonicalRoot, assetsFile))
                    {
                        continue;
                    }

                    assetsFiles++;
                    var paths = new List<string>();
                    string? restoredProjectPath = null;
                    ReadAssetsFile(assetsFile, canonicalRoot, trust, reportedRefusals, [], paths, new HashSet<string>(StringComparer.OrdinalIgnoreCase), projectPath => restoredProjectPath = projectPath);
                    var projectDirectory = OwningProjectDirectory(assetsFile, restoredProjectPath, canonicalRoot);
                    if (projectDirectory is not null)
                    {
                        offers.Add((projectDirectory, paths));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Best-effort, like the merged list: what was read before the failure counts.
            }

            ProjectOffersByRoot[canonicalRoot] = offers;
            return offers;
        }
    }

    private static readonly Dictionary<string, List<(string ProjectDirectory, IReadOnlyList<string> Paths)>> ProjectOffersByRoot = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, List<(string ProjectDirectory, IReadOnlyDictionary<string, ImmutableArray<string>> AliasesByAssembly)>> AliasesByRoot = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     The extern aliases each project's restore output gives its compile assets (issue #157),
    ///     one entry per assets file that names any, in path order, keyed by the project's
    ///     directory. NuGet writes a <c>PackageReference</c>'s <c>Aliases</c> onto the compile
    ///     assets of that package alone (a transitive package's assets carry none), as
    ///     <c>"lib/net8.0/NodaTime.dll": { "aliases": "Time" }</c>; the result maps the asset's
    ///     assembly simple name (its file name) to the aliases, across every target of the file.
    ///     An assets file without the text <c>"aliases"</c> is not parsed.
    /// </summary>
    internal static IReadOnlyList<(string ProjectDirectory, IReadOnlyDictionary<string, ImmutableArray<string>> AliasesByAssembly)> GetCompileAliasesByProject(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return [];
        }

        string canonicalRoot;
        try
        {
            canonicalRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return [];
        }

        lock (ResultsLock)
        {
            if (AliasesByRoot.TryGetValue(canonicalRoot, out var cached))
            {
                return cached;
            }

            var result = new List<(string, IReadOnlyDictionary<string, ImmutableArray<string>>)>();
            var assetsFiles = 0;
            try
            {
                foreach (var assetsFile in SafeFileRead.EnumerateTreeFiles(canonicalRoot, "project.assets.json"))
                {
                    if (assetsFiles >= MaxAssetsFiles)
                    {
                        break;
                    }

                    if (PathSegments.IsUnderNodeModules(canonicalRoot, assetsFile))
                    {
                        continue;
                    }

                    assetsFiles++;
                    if (!SafeFileRead.TryReadAllText(assetsFile, out var text) || !text.Contains("\"aliases\"", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (ReadCompileAliases(text) is { Aliases.Count: > 0 } read && OwningProjectDirectory(assetsFile, read.ProjectPath, canonicalRoot) is { } projectDirectory)
                    {
                        result.Add((projectDirectory, read.Aliases));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Best effort: what was read before the failure counts.
            }

            AliasesByRoot[canonicalRoot] = result;
            return result;
        }
    }

    /// <summary>
    ///     Whether every C#, Visual Basic and F# project under <paramref name="root" /> has its
    ///     restore output in the default place (<c>obj/project.assets.json</c> beside it): then a
    ///     restore would change nothing, and advising one is wrong. A tree without projects, or with
    ///     any project that has none (a legacy project, another output layout), answers false.
    ///     The answer is cached per root (see <see cref="ResetCache" />): the methods walker asks
    ///     from every file that holds a call it must classify.
    /// </summary>
    internal static bool IsEveryProjectRestored(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string key;
        try
        {
            key = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        lock (ResultsLock)
        {
            if (RestoredByRoot.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var restored = ScanEveryProjectRestored(key);
        lock (ResultsLock)
        {
            RestoredByRoot[key] = restored;
        }

        return restored;
    }

    private static readonly Dictionary<string, bool> RestoredByRoot = new(StringComparer.Ordinal);

    private static bool ScanEveryProjectRestored(string root)
    {
        try
        {
            var canonicalRoot = TargetFrameworkDetection.ProjectContextRoot(root);
            var any = false;
            foreach (var pattern in new[] { "*.csproj", "*.vbproj", "*.fsproj" })
            {
                foreach (var project in SafeFileRead.EnumerateTreeFiles(canonicalRoot, pattern))
                {
                    if (MsBuildImports.IsUnderBuildDirectory(canonicalRoot, project) || PathSegments.IsUnderNodeModules(canonicalRoot, project))
                    {
                        continue;
                    }

                    any = true;
                    if (!File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project))!, "obj", "project.assets.json")))
                    {
                        return false;
                    }
                }
            }

            return any;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static (string? ProjectPath, Dictionary<string, ImmutableArray<string>> Aliases)? ReadCompileAliases(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var projectPath = root.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object &&
                              project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object &&
                              restore.TryGetProperty("projectPath", out var projectPathElement) && projectPathElement.ValueKind == JsonValueKind.String
                ? projectPathElement.GetString()
                : null;
            var aliases = new Dictionary<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
            if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            {
                return (projectPath, aliases);
            }

            // Targets in name order, so a name two targets alias differently keeps one answer
            // whatever order the file lists them in.
            foreach (var target in targets.EnumerateObject().OrderBy(target => target.Name, StringComparer.Ordinal))
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var library in target.Value.EnumerateObject())
                {
                    if (library.Value.ValueKind != JsonValueKind.Object || !library.Value.TryGetProperty("compile", out var compile) || compile.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var asset in compile.EnumerateObject())
                    {
                        if (asset.Value.ValueKind != JsonValueKind.Object
                            || !asset.Value.TryGetProperty("aliases", out var value) || value.ValueKind != JsonValueKind.String
                            || !asset.Name.EndsWith(Constants.AssemblyExtension, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var name = Path.GetFileNameWithoutExtension(asset.Name.Replace('\\', '/').Split('/')[^1]);
                        var parsed = ExternAliases.Parse(value.GetString());
                        if (name.Length > 0 && parsed.Length > 0)
                        {
                            aliases.TryAdd(name, parsed);
                        }
                    }
                }
            }

            return (projectPath, aliases);
        }
    }

    /// <summary>
    ///     Forgets every per-root result. The MCP server calls this before each tool call so a tree
    ///     restored or edited between two calls is read fresh, as a new process would read it.
    /// </summary>
    internal static void ResetCache()
    {
        lock (ResultsLock)
        {
            ResultsByRoot.Clear();
            ProjectOffersByRoot.Clear();
            AliasesByRoot.Clear();
            RestoredByRoot.Clear();
        }
    }

    /// <summary>
    ///     The directory of the project an assets file was restored for. The file names its project
    ///     in <c>project.restore.projectPath</c>, which holds under every layout; the folder
    ///     holding <c>obj</c> is only right for the default one (an artifacts layout or a redirected
    ///     <c>BaseIntermediateOutputPath</c> puts the file elsewhere). The recorded path is used only
    ///     when it names a directory inside the scan root (checked by path before the
    ///     directory is looked up, so tree content cannot make Dosai probe any other location) that exists; a restore done on another machine
    ///     records a location that is not here, and then the one project file of that name in the tree
    ///     stands for it.
    /// </summary>
    internal static string? OwningProjectDirectory(string assetsFile, string? restoredProjectPath, string scanRoot)
    {
        if (!string.IsNullOrWhiteSpace(restoredProjectPath))
        {
            try
            {
                var recorded = restoredProjectPath.Replace('\\', Path.DirectorySeparatorChar);
                var named = Path.GetDirectoryName(recorded);
                if (!string.IsNullOrEmpty(named) && Path.IsPathRooted(named))
                {
                    // The containment decision is lexical and comes first: a recorded path is tree
                    // content, and a path outside the scan root (another drive included) must not
                    // be probed at all.
                    var full = Path.GetFullPath(named);
                    if (SafeFileRead.IsWithinRoot(full, scanRoot) && Directory.Exists(full))
                    {
                        return full;
                    }
                }

                // Restored elsewhere (a CI machine) and scanned as a copy: the project file name
                // still names the project when exactly one file of that name sits in the tree.
                var projectFileName = Path.GetFileName(recorded);
                if (projectFileName.Length > 0 && PathSegments.IsSafeSegment(projectFileName))
                {
                    var matches = SafeFileRead.EnumerateTreeFiles(scanRoot, projectFileName)
                        .Where(match => !PathSegments.IsUnderNodeModules(scanRoot, match))
                        .Take(2)
                        .ToList();
                    if (matches.Count == 1 && Path.GetDirectoryName(Path.GetFullPath(matches[0])) is { } byName)
                    {
                        return byName;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                // A malformed recorded path falls back to the folder layout.
            }
        }

        return Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(assetsFile)));
    }

    public static NuGetRestoreSummary GetSummary(string? root) => ResolveRoot(root).Summary;

    /// <summary>One-line restore-output diagnostics for the root (empty when nothing was found).</summary>
    public static IReadOnlyList<string> GetDiagnostics(string? root) => ResolveRoot(root).Diagnostics;

    /// <summary>
    ///     Builds a metadata reference from file bytes instead of a mapped file: a mapped path
    ///     stays locked for the process lifetime on Windows, and the NuGet packages cache is a
    ///     shared system location no inspection may lock (see the file-locking policy in
    ///     AGENTS.md). Unreadable files return null and are the caller's problem to skip.
    /// </summary>
    public static PortableExecutableReference? TryCreateUnpinnedReference(string assemblyPath)
    {
        try
        {
            // The confined open, with the machine-configured package folders allowed: under the
            // MCP server's confinement a package assembly legitimately sits outside the root.
            using var stream = SafeFileRead.OpenRead(assemblyPath, TrustedPackageFolderRoots());
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return MetadataReference.CreateFromImage(ImmutableArray.Create(memory.ToArray()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static RootResult ResolveRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return new RootResult([], new NuGetRestoreSummary(0, 0), [], new HashSet<string>(SafeFileRead.PathComparer));
        }
        string canonicalRoot;
        try
        {
            // A single-file root reads the restore output of the file's directory, like every
            // other project-context lookup; enumerating the file itself as a directory resolved
            // nothing and warned that the scan root was unreadable.
            canonicalRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return new RootResult([], new NuGetRestoreSummary(0, 0), [], new HashSet<string>(SafeFileRead.PathComparer));
        }

        lock (ResultsLock)
        {
            if (ResultsByRoot.TryGetValue(canonicalRoot, out var cached))
            {
                return cached;
            }
            var resolved = ResolveUncached(canonicalRoot);
            ResultsByRoot[canonicalRoot] = resolved;
            return resolved;
        }
    }

    private static RootResult ResolveUncached(string root)
    {
        var referencePaths = new List<string>();
        var referenceFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraryDirectories = new HashSet<string>(SafeFileRead.PathComparer);
        var assetsFiles = 0;
        var declaredPackages = 0;
        var diagnostics = new List<string>();
        // Refusals are reported once per distinct entry per root: every project's assets file
        // of one machine names the same package folders.
        var reportedRefusals = new HashSet<string>(StringComparer.Ordinal);
        var trust = new PackageFolderTrust();
        try
        {
            foreach (var assetsFile in SafeFileRead.EnumerateTreeFiles(root, "project.assets.json"))
            {
                if (assetsFiles >= MaxAssetsFiles)
                {
                    break;
                }

                if (PathSegments.IsUnderNodeModules(root, assetsFile))
                {
                    // An npm package's restore output is not the tree's (issue #153).
                    continue;
                }
                assetsFiles++;
                declaredPackages += ReadAssetsFile(assetsFile, root, trust, reportedRefusals, diagnostics, referencePaths, referenceFileNames, libraryDirectories: libraryDirectories);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Discovery is best-effort; whatever was resolved before the failure still counts.
        }

        if (assetsFiles > 0 && referencePaths.Count > 0)
        {
            diagnostics.Add($"Resolved {referencePaths.Count} package assemblies from NuGet restore output ({assetsFiles} project.assets.json).");
        }
        else if (assetsFiles > 0 && declaredPackages > 0)
        {
            // Only when packages are declared: a project with no package dependencies resolves
            // none by definition, and telling its user to restore sends them after a problem
            // that does not exist (issue #67).
            diagnostics.Add("Found project.assets.json but no package assemblies were resolved; the NuGet packages cache may be missing (run dotnet restore).");
        }

        // An analyst-named folder the checks refused is named once per root: the value was an
        // explicit decision, so its refusal must reach the report (issue #138).
        foreach (var refusal in AnalystTrustedPackageFolders().Refusals)
        {
            if (reportedRefusals.Add(refusal))
            {
                diagnostics.Add(refusal);
            }
        }

        return new RootResult(referencePaths, new NuGetRestoreSummary(assetsFiles, referencePaths.Count), diagnostics, libraryDirectories);
    }

    /// <summary>Resolves one assets file's package assemblies; returns how many package libraries it declares.</summary>
    private static int ReadAssetsFile(string assetsFile, string scanRoot, PackageFolderTrust trust, HashSet<string> reportedRefusals, List<string> diagnostics, List<string> referencePaths, HashSet<string> referenceFileNames, Action<string?>? onProjectPath = null, HashSet<string>? libraryDirectories = null)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(SafeFileRead.TryReadAllText(assetsFile, out var assetsContent) ? assetsContent : throw new IOException("the assets file could not be read through the confined open"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        using (document)
        {
            if (onProjectPath is not null)
            {
                onProjectPath(document.RootElement.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object &&
                              project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object &&
                              restore.TryGetProperty("projectPath", out var projectPathElement) && projectPathElement.ValueKind == JsonValueKind.String
                    ? projectPathElement.GetString()
                    : null);
            }

            var relativeAssetsFile = Path.GetRelativePath(scanRoot, assetsFile);
            var libraryPaths = ReadLibraryPaths(document.RootElement);
            var packageFolders = ReadTrustedPackageFolders(document.RootElement, scanRoot, relativeAssetsFile, libraryPaths.Keys.ToList(), trust, reportedRefusals, diagnostics);
            if (libraryDirectories is not null)
            {
                AddLibraryDirectories(packageFolders, libraryPaths.Values.Concat(ReadDownloadDependencyPaths(document.RootElement)), libraryDirectories);
            }

            if (packageFolders.Count == 0 || libraryPaths.Count == 0 || !document.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
            {
                return libraryPaths.Count;
            }

            // Targets are visited highest-TFM-first so a multi-targeted project contributes the
            // assemblies its primary (newest) TFM compiles against; with JSON order, a
            // netstandard facade listed first could shadow the net8.0+ assembly for every
            // shared package. Cross-file dedupe stays first-wins, per package.
            var rankedTargets = targets.EnumerateObject()
                .OrderByDescending(target => TargetFrameworkRank(target.Name))
                .ThenBy(target => target.Name, StringComparer.Ordinal);
            foreach (var target in rankedTargets)
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var library in target.Value.EnumerateObject())
                {
                    // Only package libraries live in the cache; project references resolve to
                    // sibling project output, which only exists after a build.
                    if (!libraryPaths.TryGetValue(library.Name, out var libraryPath) || library.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    // Compile assets are what the compiler references; runtime assets are the
                    // fallback for packages (analyzers, some native packages) that carry none.
                    var assetNames = ReadAssetNames(library.Value, "compile");
                    if (assetNames.Count == 0)
                    {
                        assetNames = ReadAssetNames(library.Value, "runtime");
                    }
                    if (!TrySplitIntoSegments(libraryPath, out var librarySegments))
                    {
                        Refuse(reportedRefusals, diagnostics, $"library:{libraryPath}",
                            $"library path '{libraryPath}' of package '{library.Name}' in {relativeAssetsFile} was skipped: only a relative path of plain path segments is accepted.");
                        continue;
                    }
                    foreach (var assetName in assetNames)
                    {
                        if (!TrySplitIntoSegments(assetName, out var assetSegments))
                        {
                            Refuse(reportedRefusals, diagnostics, $"asset:{assetName}",
                                $"asset path '{assetName}' of package '{library.Name}' in {relativeAssetsFile} was skipped: only a relative path of plain path segments is accepted.");
                            continue;
                        }
                        foreach (var packageFolder in packageFolders)
                        {
                            var candidate = Path.Combine([packageFolder.FullPath, .. librarySegments, .. assetSegments]);
                            var fileName = Path.GetFileName(candidate);
                            if (!fileName.EndsWith(Constants.AssemblyExtension, StringComparison.OrdinalIgnoreCase) || referenceFileNames.Contains(fileName))
                            {
                                break;
                            }
                            if (!File.Exists(candidate))
                            {
                                continue;
                            }
                            if (packageFolder.InTree && ResolvesOutsideTheFolder(candidate, packageFolder.FullPath))
                            {
                                // The folder and the path are the tree's own, so the tree can link
                                // them anywhere: the assembly only counts when it resolves back
                                // into the folder. Machine-configured folders keep the lexical
                                // path alone, because some installations legitimately link
                                // package directories and the tree cannot plant links there.
                                Refuse(reportedRefusals, diagnostics, $"escape:{libraryPath}:{assetName}",
                                    $"package assembly '{libraryPath}/{assetName}' of package '{library.Name}' in {relativeAssetsFile} was skipped: its resolved location leaves the package folder.");
                                break;
                            }
                            referencePaths.Add(candidate);
                            referenceFileNames.Add(fileName);
                            break;
                        }
                    }
                }
            }

            return libraryPaths.Count;
        }
    }

    /// <summary>
    ///     The directory of every package library in every in-tree package folder the assets file
    ///     names (<c>&lt;folder&gt;/&lt;id&gt;/&lt;version&gt;</c>), whether or not a compile asset
    ///     of it was selected: the selected list keeps one file per name across the tree, and a
    ///     second version of a package is restore cache all the same. The reference packs a
    ///     project downloads (<c>downloadDependencies</c>, such as an older
    ///     <c>Microsoft.NETCore.App.Ref</c>) are restored into the same folder and count too.
    /// </summary>
    private static void AddLibraryDirectories(List<TrustedPackageFolder> packageFolders, IEnumerable<string> libraryPaths, HashSet<string> libraryDirectories)
    {
        foreach (var packageFolder in packageFolders)
        {
            if (!packageFolder.InTree)
            {
                continue;
            }

            foreach (var libraryPath in libraryPaths)
            {
                if (TrySplitIntoSegments(libraryPath, out var segments))
                {
                    libraryDirectories.Add(Path.Combine([packageFolder.FullPath, .. segments]));
                }
            }
        }
    }

    /// <summary>
    ///     The package library directories inside the tree that the tree's restore output names
    ///     (<see cref="AddLibraryDirectories" />), compared with the platform's path comparer.
    /// </summary>
    internal static IReadOnlySet<string> GetRestoredLibraryDirectories(string? root) => ResolveRoot(root).LibraryDirectories;

    /// <summary>
    ///     The assembly version of one package asset a project.assets.json lists, read from the
    ///     assembly's metadata under the same trust rules as <see cref="GetReferencePaths" />:
    ///     only trusted package folders, only plain path segments, and an in-tree folder's
    ///     asset must resolve back into the folder. Null when the file cannot be found or read
    ///     (a package missing from the cache), which callers treat as unknown.
    /// </summary>
    internal static Version? ReadAssetAssemblyVersion(string scanRoot, IReadOnlyList<string> packageFolderEntries, string libraryPath, string assetName)
    {
        try
        {
            if (!TrySplitIntoSegments(libraryPath, out var librarySegments) || !TrySplitIntoSegments(assetName, out var assetSegments))
            {
                return null;
            }

            var trust = new PackageFolderTrust();
            foreach (var entry in packageFolderEntries)
            {
                var (refusal, fullPath, inTree) = Classify(entry, scanRoot, trust.ConfiguredRoots);
                if (refusal != PackageFolderRefusal.None || fullPath is null)
                {
                    continue;
                }

                var candidate = Path.Combine([fullPath, .. librarySegments, .. assetSegments]);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (inTree && ResolvesOutsideTheFolder(candidate, fullPath))
                {
                    return null;
                }

                return CompilationReferenceSet.ReadRestoredVersion(candidate);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Best-effort: an unreadable asset has an unknown version.
        }

        return null;
    }

    /// <summary>
    ///     True when the candidate's physical location (every existing component resolved
    ///     through its links) leaves the package folder's physical location: an in-tree folder
    ///     is tree content, and a link inside it, or one on the way to it, can point anywhere.
    ///     A candidate that cannot be resolved counts as outside, never as accepted.
    /// </summary>
    private static bool ResolvesOutsideTheFolder(string candidate, string packageFolder)
    {
        var physicalCandidate = SafeFileRead.TryResolvePhysicalPath(candidate);
        var physicalFolder = SafeFileRead.TryResolvePhysicalPath(packageFolder);
        return physicalCandidate is null || physicalFolder is null || !SafeFileRead.IsWithinRoot(physicalCandidate, physicalFolder);
    }

    /// <summary>
    ///     Splits a tree-content path into plain segments (<see cref="PathSegments.IsSafeSegment" />
    ///     for every one, on both separators) so it can be joined onto a machine directory
    ///     without an absolute value discarding the directory or <c>..</c> walking out of it.
    /// </summary>
    private static bool TrySplitIntoSegments(string value, out string[] segments)
    {
        var parts = value.Split('/', '\\');
        foreach (var part in parts)
        {
            if (!PathSegments.IsSafeSegment(part))
            {
                segments = [];
                return false;
            }
        }
        segments = parts;
        return true;
    }

    private static void Refuse(HashSet<string> reportedRefusals, List<string> diagnostics, string key, string message)
    {
        if (reportedRefusals.Add(key))
        {
            diagnostics.Add(message);
        }
    }

    /// <summary>Rank a target framework name: net major version descending, netstandard lowest, unknown shapes neutral.</summary>
    private static int TargetFrameworkRank(string targetFramework)
    {
        var name = targetFramework.Split('/')[0].Trim();
        if (name.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }
        var match = TargetFrameworkRegex.Match(name);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : 0;
    }

    private static readonly System.Text.RegularExpressions.Regex TargetFrameworkRegex =
        new(@"^net(\d+)\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    internal static List<string> ReadPackageFolderEntries(JsonElement root)
    {
        var folders = new List<string>();
        if (root.TryGetProperty("packageFolders", out var packageFolders))
        {
            if (packageFolders.ValueKind == JsonValueKind.Object)
            {
                folders.AddRange(packageFolders.EnumerateObject().Select(folder => folder.Name).Where(name => !string.IsNullOrWhiteSpace(name)));
            }
            else if (packageFolders.ValueKind == JsonValueKind.Array)
            {
                folders.AddRange(packageFolders.EnumerateArray()
                    .Select(folder => folder.ValueKind == JsonValueKind.Object && folder.TryGetProperty("path", out var path) ? path.GetString() : null)
                    .OfType<string>());
            }
        }
        return folders;
    }

    /// <summary>Why a packageFolders entry may not be read; <see cref="None" /> means it may.</summary>
    internal enum PackageFolderRefusal
    {
        None,
        UncPath,
        NotAbsolute,
        UnresolvablePath,
        OutsideTrustedRoots,

        /// <summary>The entry names a folder inside the scanned tree, but that folder resolves through a link to a location outside it.</summary>
        TreeFolderResolvesOutside,
    }

    /// <summary>
    ///     Decides whether one non-empty <c>packageFolders</c> entry from project.assets.json
    ///     may be read. The entry names a folder on the analyst's machine, but the file it
    ///     sits in is tree content, so only locations the operator's environment, the scanned
    ///     tree, or its own NuGet.config configure are accepted. The UNC check is a
    ///     string-shape test that runs first, so refusing a network location never touches
    ///     it. An in-tree folder is compared physically: the folder itself can be a link, and
    ///     a link resolves to a location the written path never names. Internal for tests.
    /// </summary>
    internal static PackageFolderRefusal ClassifyPackageFolder(string entry, string scanRoot, IReadOnlyList<string>? configuredRoots = null)
        => Classify(entry, scanRoot, configuredRoots).Refusal;

    /// <summary>One accepted <c>packageFolders</c> entry with what the trust decision used.</summary>
    private readonly record struct TrustedPackageFolder(string Entry, string FullPath, bool InTree);

    /// <summary>
    ///     The full decision for one entry: why it may not be read (<see cref="PackageFolderRefusal.None" />
    ///     means it may), the normalized folder, and whether the scanned tree itself decides
    ///     where the folder sits (so the caller must re-check every read physically).
    /// </summary>
    private static (PackageFolderRefusal Refusal, string? FullPath, bool InTree) Classify(string entry, string scanRoot, IReadOnlyList<string>? configuredRoots)
    {
        if (IsUncShaped(entry))
        {
            return (PackageFolderRefusal.UncPath, null, false);
        }

        if (!Path.IsPathRooted(entry))
        {
            return (PackageFolderRefusal.NotAbsolute, null, false);
        }

        if (NormalizeFolder(entry) is not { } full)
        {
            return (PackageFolderRefusal.UnresolvablePath, null, false);
        }

        var isTreeFolder = IsTreePackageFolder(full, scanRoot, out var resolvesOutside);
        if (isTreeFolder)
        {
            return (PackageFolderRefusal.None, full, true);
        }
        if (resolvesOutside)
        {
            // The written path claims the tree, but the folder resolves out of it through a
            // link: refused, with the packages it was to supply named in the diagnostic.
            return (PackageFolderRefusal.TreeFolderResolvesOutside, full, false);
        }

        configuredRoots ??= ConfiguredPackageFolderRoots();
        foreach (var configured in configuredRoots)
        {
            if (string.Equals(full, configured, SafeFileRead.PathComparison))
            {
                return (PackageFolderRefusal.None, full, false);
            }
        }

        return (PackageFolderRefusal.OutsideTrustedRoots, full, false);
    }

    /// <summary>
    ///     True when the folder sits in the scanned tree, compared physically: an entry can
    ///     name an in-tree link whose target is outside, and only the resolved location says
    ///     where the tree's content actually sits. The written path is compared against the
    ///     scan root in both spellings (the root the caller gave and its physical form),
    ///     because the tree is regularly reached through an alias, as /tmp is /private/tmp on
    ///     macOS. When the written path claims the tree while the physical location is outside
    ///     it, <paramref name="resolvesOutside" /> is true and the entry is refused. An
    ///     unresolvable side keeps the lexical answer, and every read from the folder stays
    ///     subject to the physical containment check.
    /// </summary>
    private static bool IsTreePackageFolder(string full, string scanRoot, out bool resolvesOutside)
    {
        resolvesOutside = false;
        var physicalFull = SafeFileRead.TryResolvePhysicalPath(full);
        var physicalRoot = SafeFileRead.TryResolvePhysicalPath(scanRoot);
        if (physicalFull is not null && physicalRoot is not null)
        {
            if (SafeFileRead.IsWithinRoot(physicalFull, physicalRoot))
            {
                return true;
            }
            // The written path may claim the tree through its alias spelling while the folder
            // resolves outside it: a link in the tree points out, so the entry is refused
            // rather than followed.
            if (IsUnderRoot(physicalRoot, full) || IsUnderRoot(scanRoot, full))
            {
                resolvesOutside = true;
                return false;
            }
            return false;
        }

        return IsUnderRoot(scanRoot, full) || (physicalRoot is not null && IsUnderRoot(physicalRoot, full));
    }

    /// <summary>
    ///     The package folder entries an assets file declares, filtered to the trusted ones.
    ///     Each refused entry is skipped with a diagnostic naming it, once per distinct entry
    ///     per root, and resolution proceeds with what is left.
    /// </summary>
    private static List<TrustedPackageFolder> ReadTrustedPackageFolders(JsonElement root, string scanRoot, string relativeAssetsFile, IReadOnlyCollection<string> libraryIds, PackageFolderTrust trust, HashSet<string> reportedRefusals, List<string> diagnostics)
    {
        var trusted = new List<TrustedPackageFolder>();
        foreach (var entry in ReadPackageFolderEntries(root))
        {
            var (refusal, fullPath, inTree) = Classify(entry, scanRoot, trust.ConfiguredRoots);
            if (refusal == PackageFolderRefusal.None && fullPath is not null)
            {
                trusted.Add(new TrustedPackageFolder(entry, fullPath, inTree));
            }
            else if (reportedRefusals.Add(entry))
            {
                diagnostics.Add(refusal == PackageFolderRefusal.TreeFolderResolvesOutside
                    ? TreeEscapeDiagnostic(entry, relativeAssetsFile, libraryIds)
                    : RefusalDiagnostic(entry, refusal));
            }
        }

        return trusted;
    }

    /// <summary>
    ///     The refusal for a folder that names an in-tree location but resolves outside it
    ///     through a link: the diagnostic names the entry, the assets file, and the packages
    ///     the folder was to supply (up to eight, then the count), never the resolved outside
    ///     location.
    /// </summary>
    private static string TreeEscapeDiagnostic(string entry, string relativeAssetsFile, IReadOnlyCollection<string> libraryIds)
    {
        const int MaxNamedPackages = 8;
        var named = libraryIds.Take(MaxNamedPackages).Order(StringComparer.Ordinal).ToList();
        var packages = named.Count > 0
            ? string.Join(", ", named) + (libraryIds.Count > MaxNamedPackages ? $" and {libraryIds.Count - MaxNamedPackages} more" : string.Empty)
            : "the packages it holds";
        return $"packageFolders entry '{entry}' in {relativeAssetsFile} was skipped: it resolves outside the scanned tree, so {libraryIds.Count} declared package(s) ({packages}) were not read from it.";
    }

    private static string RefusalDiagnostic(string entry, PackageFolderRefusal refusal) => refusal switch
    {
        PackageFolderRefusal.UncPath => $"packageFolders entry '{entry}' in project.assets.json was skipped: UNC network paths are not accepted as package folders.",
        PackageFolderRefusal.NotAbsolute => $"packageFolders entry '{entry}' in project.assets.json was skipped: the path is not absolute.",
        PackageFolderRefusal.UnresolvablePath => $"packageFolders entry '{entry}' in project.assets.json was skipped: the path could not be resolved.",
        _ => $"packageFolders entry '{entry}' in project.assets.json was skipped: the folder is outside the scanned tree and is not a packages folder this machine configures (NUGET_PACKAGES, NUGET_FALLBACK_PACKAGES, the default global packages folder, or the user-level NuGet.Config); name it with --trust-package-folder or DOSAI_TRUSTED_PACKAGE_FOLDERS to trust it for this run (issue #138).",
    };

    /// <summary>
    ///     A UNC path shape (<c>\\server\share</c> or <c>//server/share</c>, the
    ///     <c>\\?\UNC\</c> device form included): not a local path. A string test on purpose,
    ///     run before any file system probe, so refusing a network location never touches it.
    /// </summary>
    private static bool IsUncShaped(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>An absolute folder path with trailing separators removed, or null when it cannot be resolved.</summary>
    private static string? NormalizeFolder(string path)
    {
        try
        {
            var trimmed = path.TrimEnd('\\', '/');
            return Path.GetFullPath(trimmed.Length == 0 ? path : trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsUnderRoot(string root, string fullFolder)
    {
        try
        {
            var relative = Path.GetRelativePath(root, fullFolder);
            return relative.Length == 0
                || relative == "."
                || (!relative.StartsWith("../", StringComparison.Ordinal)
                    && !relative.StartsWith(@"..\", StringComparison.Ordinal)
                    && relative != ".."
                    && !Path.IsPathRooted(relative));
        }
        catch (ArgumentException)
        {
            // Another root (a different drive on Windows): not under the scan root.
            return false;
        }
    }

    /// <summary>
    ///     The configured package folder roots the confined open must keep allowing, or none
    ///     when no confinement scope is active: only a confined open consults them, and reading
    ///     the user-level NuGet.Config once per package assembly would cost every scan.
    /// </summary>
    internal static IReadOnlyList<string> TrustedPackageFolderRoots() =>
        SafeFileRead.CurrentConfinedRoot is null ? [] : ConfiguredPackageFolderRoots();

    /// <summary>
    ///     The package folder roots the analyst's own machine configures: <c>NUGET_PACKAGES</c>,
    ///     the folders of <c>NUGET_FALLBACK_PACKAGES</c>, NuGet's default global packages
    ///     folder, the <c>globalPackagesFolder</c> and <c>fallbackPackageFolders</c> of the
    ///     user-level NuGet.Config, the Visual Studio shared offline folder on Windows, and
    ///     the analyst-named folders of <c>--trust-package-folder</c> and
    ///     <c>DOSAI_TRUSTED_PACKAGE_FOLDERS</c> (issue #138). Nothing here is read from the
    ///     scanned tree: a NuGet.config inside it is tree content and could name any folder, so
    ///     a tree's own fallback folders count only when they sit under the scan root, which
    ///     the caller already accepts. Comparison-ready absolute paths; entries that cannot be
    ///     resolved are dropped.
    /// </summary>
    private static IReadOnlyList<string> ConfiguredPackageFolderRoots()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } environmentRoot)
        {
            candidates.Add(environmentRoot);
        }

        if (Environment.GetEnvironmentVariable("NUGET_FALLBACK_PACKAGES") is { Length: > 0 } fallbackList)
        {
            candidates.AddRange(fallbackList.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (userProfile.Length > 0)
        {
            candidates.Add(Path.Combine(userProfile, ".nuget", "packages"));
        }

        if (UserNuGetConfigPath(userProfile) is { } userConfig)
        {
            candidates.AddRange(ReadUserConfigPackageFolders(userConfig));
        }

        if (OperatingSystem.IsWindows()
            && Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) is { Length: > 0 } programFilesX86)
        {
            candidates.Add(Path.Combine(programFilesX86, "Microsoft Visual Studio", "Shared", "NuGetPackages"));
        }

        candidates.AddRange(AnalystTrustedPackageFolders().Roots);

        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            if (!IsUncShaped(candidate) && NormalizeFolder(candidate) is { } normalized)
            {
                roots.Add(normalized);
            }
        }

        return roots;
    }

    /// <summary>
    ///     Applies analyst-named trusted package folders to this execution context: the
    ///     <c>--trust-package-folder</c> option writes here, over the same storage the tests
    ///     override. The values are validated the way <see cref="AnalystTrustedPackageFolders" />
    ///     validates them, and refused values are named in the diagnostics of every root
    ///     resolved under the scope.
    /// </summary>
    internal static IDisposable ApplyTrustedPackageFolders(params string[] folders) => OverrideTrustedPackageFoldersForTesting(folders);

    /// <summary>
    ///     The analyst-named package folders of this execution context (the
    ///     <c>--trust-package-folder</c> option and <c>DOSAI_TRUSTED_PACKAGE_FOLDERS</c>,
    ///     path-list separated), validated one by one: absolute, local, existing (issue #138).
    ///     A refused value is named in a diagnostic; valid values are comparison-ready roots.
    /// </summary>
    private static (List<string> Roots, List<string> Refusals) AnalystTrustedPackageFolders()
    {
        var roots = new List<string>();
        var refusals = new List<string>();
        var environmentFolders = Environment.GetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS") is { Length: > 0 } environmentList
            ? environmentList.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        foreach (var value in (TrustedPackageFoldersOverride.Value ?? []).Concat(environmentFolders))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (IsUncShaped(value))
            {
                refusals.Add($"trusted package folder '{value}' was refused: network (UNC) and device paths are not accepted.");
                continue;
            }

            if (!Path.IsPathFullyQualified(value))
            {
                refusals.Add($"trusted package folder '{value}' was refused: the path is not absolute.");
                continue;
            }

            if (NormalizeFolder(value) is not { } normalized)
            {
                refusals.Add($"trusted package folder '{value}' was refused: the path could not be resolved.");
                continue;
            }

            if (!Directory.Exists(normalized))
            {
                refusals.Add($"trusted package folder '{value}' was refused: the folder does not exist.");
                continue;
            }

            if (!roots.Contains(normalized, StringComparer.Ordinal))
            {
                roots.Add(normalized);
            }
        }

        return (roots, refusals);
    }

    /// <summary>The user-level NuGet.Config NuGet itself reads, or null when there is none.</summary>
    private static string? UserNuGetConfigPath(string userProfile)
    {
        var directory = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet")
            : userProfile.Length > 0 ? Path.Combine(userProfile, ".nuget", "NuGet") : null;
        if (directory is null)
        {
            return null;
        }

        foreach (var fileName in new[] { "NuGet.Config", "NuGet.config", "nuget.config" })
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    ///     The <c>config/globalPackagesFolder</c> value and every <c>fallbackPackageFolders</c>
    ///     entry of one user-level NuGet.Config. A relative value resolves against the config
    ///     file's directory, the way NuGet reads it. Internal for tests.
    /// </summary>
    internal static List<string> ReadUserConfigPackageFolders(string configFile)
    {
        try
        {
            var document = XDocument.Load(configFile);
            var directory = Path.GetDirectoryName(configFile);
            var globalFolders = document.Descendants("config")
                .Elements("add")
                .Where(add => string.Equals(add.Attribute("key")?.Value, "globalPackagesFolder", StringComparison.OrdinalIgnoreCase));
            var fallbackFolders = document.Descendants("fallbackPackageFolders").Elements("add");
            return globalFolders.Concat(fallbackFolders)
                .Select(add => add.Attribute("value")?.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => Path.IsPathRooted(value!) || directory is null ? value! : Path.Combine(directory, value!))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Best effort: an unreadable or malformed config contributes no folders.
            return [];
        }
    }

    /// <summary>
    ///     The machine's configured package folder roots, read once per resolution and only on
    ///     first use: trees without package folders never read the user-level NuGet.Config.
    /// </summary>
    private sealed class PackageFolderTrust
    {
        private IReadOnlyList<string>? configuredRoots;

        public IReadOnlyList<string> ConfiguredRoots => configuredRoots ??= ConfiguredPackageFolderRoots();
    }

    private static Dictionary<string, string> ReadLibraryPaths(JsonElement root)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
        {
            foreach (var library in libraries.EnumerateObject())
            {
                if (library.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var type = library.Value.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                if (!string.Equals(type, "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (library.Value.TryGetProperty("path", out var pathElement) && pathElement.GetString() is { Length: > 0 } path)
                {
                    paths[library.Name] = path;
                }
            }
        }
        return paths;
    }

    /// <summary>
    ///     The <c>&lt;id&gt;/&lt;version&gt;</c> folder paths of the packages each framework of
    ///     the project downloads, lower-cased as NuGet extracts them. Only an exact version
    ///     (<c>[1.2.3, 1.2.3]</c> or a bare <c>1.2.3</c>) names one folder; a range is skipped.
    /// </summary>
    private static List<string> ReadDownloadDependencyPaths(JsonElement root)
    {
        var paths = new List<string>();
        if (!root.TryGetProperty("project", out var project) || project.ValueKind != JsonValueKind.Object
            || !project.TryGetProperty("frameworks", out var frameworks) || frameworks.ValueKind != JsonValueKind.Object)
        {
            return paths;
        }

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (framework.Value.ValueKind != JsonValueKind.Object
                || !framework.Value.TryGetProperty("downloadDependencies", out var downloads)
                || downloads.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var download in downloads.EnumerateArray())
            {
                if (download.ValueKind != JsonValueKind.Object
                    || !download.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String
                    || !download.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String
                    || nameElement.GetString() is not { Length: > 0 } name
                    || ExactVersion(versionElement.GetString()) is not { } version)
                {
                    continue;
                }

                paths.Add(name.ToLowerInvariant() + "/" + version.ToLowerInvariant());
            }
        }

        return paths;

        static string? ExactVersion(string? range)
        {
            if (string.IsNullOrWhiteSpace(range))
            {
                return null;
            }

            var trimmed = range.Trim();
            if (trimmed[0] != '[' && trimmed[0] != '(')
            {
                return trimmed;
            }

            if (trimmed.Length < 2 || trimmed[0] != '[' || trimmed[^1] != ']')
            {
                return null;
            }

            var parts = trimmed[1..^1].Split(',', StringSplitOptions.TrimEntries);
            return parts.Length switch
            {
                1 when parts[0].Length > 0 => parts[0],
                2 when parts[0].Length > 0 && string.Equals(parts[0], parts[1], StringComparison.OrdinalIgnoreCase) => parts[0],
                _ => null
            };
        }
    }

    private static List<string> ReadAssetNames(JsonElement library, string propertyName)
    {
        if (!library.TryGetProperty(propertyName, out var assets) || assets.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        return assets.EnumerateObject()
            .Select(asset => asset.Name)
            .Where(name => name.EndsWith(Constants.AssemblyExtension, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
