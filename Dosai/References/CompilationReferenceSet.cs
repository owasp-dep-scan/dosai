using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Depscan.Infrastructure;
using Depscan.Projects;
using Microsoft.CodeAnalysis;

namespace Depscan.References;

/// <summary>
///     The metadata references of one source compilation: the tree's framework references, then
///     the managed assemblies under the tree (build output), then the restore output's package
///     assemblies in the NuGet cache - with exactly one reference per assembly simple name
///     (issue #81).
/// </summary>
/// <remarks>
///     <para>
///         Two references with one simple name make Roslyn see every type twice: a call into
///         either does not bind. A built tree routinely holds such a pair - a package that ships
///         a newer copy of a shared-framework assembly
///         (<c>Microsoft.Extensions.Logging.Abstractions</c> 9.0.10 in a net8.0 web app) is copied
///         to <c>bin/</c> beside the reference pack that already has it, and two projects'
///         outputs hold two versions of one package.
///     </para>
///     <para>
///         The highest assembly version wins, which is what the SDK's conflict resolution
///         (<c>ResolvePackageFileConflicts</c>) compiles the project against: the package copy
///         over an older framework copy, the framework over an older package copy. Equal
///         versions keep the earlier claim - framework, then build output, then restore output -
///         and two build-output copies of one version keep the ordinally smaller path, so the
///         choice never depends on the file system's enumeration order. Versions are read only
///         when a name is claimed twice, from the assembly header, and a losing candidate never
///         becomes a reference. Two build-output files of one version with other content are two
///         assemblies, not two copies of one, and that choice is a diagnostic.
///     </para>
///     <para>
///         The runtime's implementation assemblies in the tree's build or restore output never
///         become references (issue #113): the SDK compiles against reference packs, so the
///         corlib always comes from the framework references. A built Blazor WebAssembly client
///         or a self-contained publish carries <c>System.Private.CoreLib</c>, and beside a base
///         reference pack (which has none; its <c>System.Runtime</c> declares the primitive
///         types) that copy made Roslyn report CS0518 for every predefined type.
///     </para>
/// </remarks>
internal sealed class CompilationReferenceSet
{
    private const int MaxNamesInDiagnostic = 10;
    private const string CoreLibReferenceName = "System.Private.CoreLib";

    /// <summary>Claim rank on equal versions: lower claims first and keeps the name.</summary>
    private enum Origin
    {
        Framework = 0,
        BuildOutput = 1,
        RestoreCache = 2
    }

    private sealed class Entry(string key, PortableExecutableReference reference, Origin origin)
    {
        public string Key { get; set; } = key;
        public PortableExecutableReference Reference { get; set; } = reference;
        public Origin Origin { get; set; } = origin;

        public Version? Version { get; set; }
        public bool VersionRead { get; set; }
        public bool? ReferencesCoreLib { get; set; }
    }

    // Every kept reference in claim order: Roslyn enumerates a namespace's members in reference
    // order, so the order is the one the dictionary this replaced kept (framework, then the
    // tree in discovery order, then the cache), and a replaced reference keeps its slot.
    private readonly List<Entry> _slots = [];
    private readonly string? _root;
    private readonly string? _scanRoot;
    private readonly Dictionary<string, Entry> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _offered = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, string> _replacedFramework = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, string> _droppedOlder = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, string> _equalVersionTies = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, string> _runtimeImplementations = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _unreadBuildOutputs = new(StringComparer.Ordinal);
    private int _droppedOlderCount;
    private int _equalVersionTieCount;
    private int _droppedQuietly;
    private int _runtimeImplementationCount;
    private int _packageFolderSkips;
    private string? _packageFolderExample;
    private readonly HashSet<string> _packageFolderSkipped = new(SafeFileRead.PathComparer);
    private readonly Dictionary<string, string?> _packageFolderByDirectory = new(SafeFileRead.PathComparer);
    private readonly Dictionary<string, bool> _restoreOffersByPackageFolder = new(SafeFileRead.PathComparer);

    /// <summary>
    ///     The paths the tree's restore output offers, set before any build output is added. A
    ///     build-output file inside a restored package folder is skipped only when these are set
    ///     and the tree's restore output names that folder (<see cref="IsOfferedByRestore" />):
    ///     on a tree with no restore output, a <c>HintPath</c> into an in-tree package folder is
    ///     the only way its assembly binds.
    /// </summary>
    public IReadOnlyCollection<string>? RestoreOffers { get; set; }

    /// <param name="framework">The framework references, in their claim order (<see cref="FrameworkReferences.ForTree" />).</param>
    /// <param name="root">
    ///     The scan root a diagnostic names tree files by (issue #155), or null to name them by
    ///     the paths they were offered under. The paths the claim itself compares stay full.
    /// </param>
    public CompilationReferenceSet(IEnumerable<(string Key, PortableExecutableReference Reference)> framework, string? root = null)
    {
        _root = SourceDocumentPaths.Root(root ?? string.Empty);
        _scanRoot = root;
        foreach (var (key, reference) in framework)
        {
            if (!_offered.Add(key))
            {
                continue;
            }

            var entry = new Entry(key, reference, Origin.Framework);
            _slots.Add(entry);
            // The framework set is already one per name; a repeat (none today) stays as it was.
            var name = SimpleName(key);
            if (name.Length > 0)
            {
                _byName.TryAdd(name, entry);
            }
        }
    }

    /// <summary>Every path offered so far, kept or not.</summary>
    public IReadOnlyCollection<string> OfferedPaths => _offered;

    /// <summary>Whether a reference of this assembly simple name is kept.</summary>
    public bool Holds(string name) => _byName.ContainsKey(name);

    /// <summary>Offers a managed assembly found under the scanned tree (build output).</summary>
    public void AddBuildOutput(string path) => Offer(path, Origin.BuildOutput, ReadBuildOutput);

    /// <summary>Offers build output that <paramref name="create" /> makes the reference of.</summary>
    public void AddBuildOutput(string path, Func<string, PortableExecutableReference?> create) => Offer(path, Origin.BuildOutput, create);

    /// <summary>Offers a package assembly the tree's restore output names in the NuGet cache.</summary>
    public void AddRestoreCache(string path, Func<string, PortableExecutableReference?> create) => Offer(path, Origin.RestoreCache, create);

    /// <summary>
    ///     A metadata reference from the bytes of a build-output file, or null when the file cannot
    ///     be read: a build may replace or delete it during the scan. The bytes come from the
    ///     confined open, which refuses a file outside the tree, and not from a mapped path, which
    ///     stays locked on Windows for as long as the process runs.
    /// </summary>
    private PortableExecutableReference? ReadBuildOutput(string path)
    {
        try
        {
            if (SafeFileRead.TryReadAllBytes(path) is { } bytes)
            {
                return MetadataReference.CreateFromImage(System.Collections.Immutable.ImmutableArray.Create(bytes));
            }
        }
        catch (BadImageFormatException)
        {
            // Reported below, like a file that could not be opened.
        }

        _unreadBuildOutputs.Add(NameForDiagnostic(path));
        return null;
    }

    /// <summary>The diagnostic for build-output files that could not be read, or null when all were.</summary>
    public string? UnreadBuildOutputDiagnostic()
    {
        if (_unreadBuildOutputs.Count == 0)
        {
            return null;
        }

        var names = string.Join(", ", _unreadBuildOutputs.Take(MaxNamesInDiagnostic))
                    + (_unreadBuildOutputs.Count > MaxNamesInDiagnostic ? ", ..." : string.Empty);
        return string.Create(CultureInfo.InvariantCulture,
            $"{_unreadBuildOutputs.Count} build-output assembly file(s) could not be read and were left out of the "
            + $"source compilation ({names}): calls into those assemblies may not bind.");
    }

    /// <summary>
    ///     Opens a file the reference set reads with the confined open when it is tree
    ///     content: build output, and restore-cache assemblies with the trusted package roots
    ///     allowed. Machine locations (framework packs, shared runtimes) keep a raw stream -
    ///     they are not tree content, and binding depends on them while the MCP server is
    ///     confined.
    /// </summary>
    private static Stream OpenForOrigin(string path, Origin? origin) => origin switch
    {
        Origin.BuildOutput => SafeFileRead.OpenRead(path),
        Origin.RestoreCache => SafeFileRead.OpenRead(path, NuGetRestoreCache.TrustedPackageFolderRoots()),
        Origin.Framework => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
        _ => SafeFileRead.OpenRead(path),
    };

    /// <summary>The references in claim order (see <see cref="_slots" />).</summary>
    public List<PortableExecutableReference> References() => _slots.ConvertAll(entry => entry.Reference);

    /// <summary>
    ///     The references in claim order with a project's extern aliases applied by assembly simple
    ///     name (issue #157): the kept copy of a name takes the aliases whichever origin supplied it.
    /// </summary>
    public List<MetadataReference> References(IReadOnlyDictionary<string, System.Collections.Immutable.ImmutableArray<string>> aliasesByName)
    {
        var references = AliasCompilations.WithAliases(_slots.Select(entry => (SimpleName(entry.Key), entry.Reference)), aliasesByName);
        for (var index = 0; index < references.Count; index++)
        {
            if (_slots[index].Origin == Origin.BuildOutput)
            {
                BuildOutputReferences.AddOrUpdate(references[index], BuildOutputMarker);
            }
        }

        return references;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MetadataReference, object> BuildOutputReferences = new();
    private static readonly object BuildOutputMarker = new();

    /// <summary>
    ///     Whether <paramref name="reference" /> is a kept build-output file of an aliased set
    ///     (<see cref="References(IReadOnlyDictionary{string, System.Collections.Immutable.ImmutableArray{string}})" />):
    ///     the alias plans read friend declarations from these and from source, never from the
    ///     framework or the restore cache.
    /// </summary>
    internal static bool IsBuildOutput(MetadataReference reference) => BuildOutputReferences.TryGetValue(reference, out _);

    /// <summary>
    ///     The kept references the tree's build or restore output gave, by simple name with their
    ///     file: one copy of each assembly for the whole tree, which can be another project's
    ///     version of a package (<see cref="PackageUrlResolver.UnionBindingDiagnostic" />).
    /// </summary>
    public IEnumerable<(string Name, string Path)> TreeBindings() =>
        _slots.Where(entry => entry.Origin != Origin.Framework).Select(entry => (SimpleName(entry.Key), entry.Key));

    /// <summary>
    ///     Every kept reference by simple name with whether it came from the framework packs and
    ///     its assembly version, read on first use (issue #148): the version a name binds is the
    ///     kept copy's, which is what a record's own bound version must be compared with.
    /// </summary>
    internal IEnumerable<(string Name, bool IsFramework, Lazy<Version?> Version)> KeptVersions() =>
        _slots.Select(entry => (SimpleName(entry.Key), entry.Origin == Origin.Framework,
            new Lazy<Version?>(() => ReadVersion(entry.Reference) ?? ReadVersion(entry.Key, entry.Origin), LazyThreadSafetyMode.ExecutionAndPublication)));

    /// <summary>
    ///     The slice diagnostics: framework references a newer tree copy replaced, and older build
    ///     output copies that were left out. Equal-version copies (the same assembly) and older
    ///     restore-cache copies (the cache was always deduplicated against the rest) only reach
    ///     the debug log.
    /// </summary>
    public List<string> Diagnostics()
    {
        var diagnostics = new List<string>();
        if (_packageFolderSkips > 0)
        {
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{_packageFolderSkips} assembly file(s) inside a restored NuGet package folder in the tree (such as {NameForDiagnostic(_packageFolderExample!)}) were not offered as build output: the folder is a restore cache, which the package's restore assets select from."));
        }

        if (UnreadBuildOutputDiagnostic() is { } unread)
        {
            diagnostics.Add(unread);
        }

        if (_runtimeImplementationCount > 0)
        {
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{_runtimeImplementationCount} runtime implementation assembly file(s) from the tree's build or restore output were left out of the source compilation ({Summarize(_runtimeImplementations, _runtimeImplementations.Count)}): the app runs on them but compiles against the reference packs, and the corlib comes from the framework references."));
        }

        if (_replacedFramework.Count > 0)
        {
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{_replacedFramework.Count} framework reference(s) were replaced by a higher-version copy from the tree's build or restore output ({Summarize(_replacedFramework, _replacedFramework.Count)}): one reference per assembly name, the highest version wins, as the SDK's conflict resolution compiles the project."));
        }

        if (_droppedOlderCount > 0)
        {
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{_droppedOlderCount} build-output assembly reference(s) were left out of the source compilation because a higher version of the same assembly is already referenced ({Summarize(_droppedOlder, _droppedOlder.Count)}): two references of one name make every call into it ambiguous."));
        }

        if (_equalVersionTieCount > 0)
        {
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{_equalVersionTieCount} build-output assembly reference(s) of the same name and assembly version as a kept one, but other content, were left out of the source compilation ({Summarize(_equalVersionTies, _equalVersionTies.Count)}): calls into that assembly bind against the kept file."));
        }

        if (_droppedQuietly > 0)
        {
            DebugLog.Count("compilation reference copies dropped quietly (same version, or an older restore-cache copy)", _droppedQuietly);
        }

        return diagnostics;

        static string Summarize(SortedDictionary<string, string> details, int count) =>
            string.Join(", ", details.Values.Take(MaxNamesInDiagnostic)) + (count > MaxNamesInDiagnostic ? ", ..." : string.Empty);
    }

    private void Offer(string path, Origin origin, Func<string, PortableExecutableReference?> create)
    {
        // A restored package folder inside the tree (Hangfire's NuGet.config names
        // %USERPROFILE%, which restore on macOS and Linux creates literally under the tree) is
        // the restore cache, not build output: offered as output, every target framework of
        // every package competed with the reference packs, and two families of the tree reported
        // tens of thousands of CS0518 errors. The check runs before the path is recorded as
        // offered, and defers to the restore offers: they alone name a path in the same package
        // folder, so a tree with no restore output keeps its HintPath into the folder.
        if (origin == Origin.BuildOutput && InRestoredPackageFolder(path) is { } packageFolder && IsOfferedByRestore(packageFolder))
        {
            if (!_packageFolderSkipped.Add(path))
            {
                return;
            }

            _packageFolderSkips++;
            _packageFolderExample ??= path;
            if (string.CompareOrdinal(path, _packageFolderExample) < 0)
            {
                _packageFolderExample = path;
            }

            return;
        }

        if (!_offered.Add(path))
        {
            return;
        }

        var name = SimpleName(path);
        if (name.Length == 0)
        {
            return;
        }

        // Issue #113: only the framework set may supply the runtime's own System.Private.*
        // assemblies (a second corlib beside a reference pack breaks every predefined type).
        if (name.StartsWith(FrameworkReferences.RuntimeImplementationPrefix, StringComparison.Ordinal))
        {
            NoteRuntimeImplementation(name, ReadVersion(path, origin));
            return;
        }

        if (!_byName.TryGetValue(name, out var existing))
        {
            if (create(path) is { } reference)
            {
                var entry = new Entry(path, reference, origin);
                _slots.Add(entry);
                _byName.Add(name, entry);
            }

            return;
        }

        var candidateVersion = ReadVersion(path, origin);
        var existingVersion = VersionOf(existing);
        var comparison = Compare(candidateVersion, existingVersion);
        var wins = comparison > 0
                   || comparison == 0 && (origin < existing.Origin || origin == existing.Origin && string.CompareOrdinal(path, existing.Key) < 0);
        if (!wins)
        {
            if (comparison < 0 && origin == Origin.BuildOutput)
            {
                _droppedOlderCount++;
                _droppedOlder.TryAdd(name, $"{name} {Display(candidateVersion)} under {Display(existingVersion)}");
            }
            else if (!NoteEqualVersionTie(name, origin, existing, comparison, kept: existing.Key, dropped: path, candidateVersion))
            {
                _droppedQuietly++;
            }

            return;
        }

        if (create(path) is not { } winner)
        {
            return;
        }

        // A runtime implementation file (it names System.Private.CoreLib, where its facades
        // forward) must not replace a reference that does not: a net10.0 client's System.Runtime
        // over a 9.0 pack's would move the forwarded types to a corlib the compilation lacks.
        // Package copies reference System.Runtime and keep replacing (issue #81).
        var winnerReferencesCoreLib = ReferencesCoreLib(winner);
        if (winnerReferencesCoreLib && !(existing.ReferencesCoreLib ??= ReferencesCoreLib(existing.Reference)))
        {
            NoteRuntimeImplementation(name, candidateVersion);
            return;
        }

        var tie = NoteEqualVersionTie(name, origin, existing, comparison, kept: path, dropped: existing.Key, candidateVersion);

        if (existing.Origin == Origin.Framework && comparison > 0)
        {
            _replacedFramework.TryAdd(name, $"{name} {Display(candidateVersion)} over {Display(existingVersion)}");
        }
        else if (comparison > 0 && existing.Origin == Origin.BuildOutput)
        {
            _droppedOlderCount++;
            _droppedOlder.TryAdd(name, $"{name} {Display(existingVersion)} under {Display(candidateVersion)}");
        }
        else if (!tie)
        {
            _droppedQuietly++;
        }

        // The slot is kept, so the name's position in the claim order survives.
        existing.Key = path;
        existing.Reference = winner;
        existing.Origin = origin;
        existing.Version = candidateVersion;
        existing.VersionRead = true;
        existing.ReferencesCoreLib = winnerReferencesCoreLib;
    }

    /// <summary>
    ///     Records a tie between two build-output files of one name and assembly version whose
    ///     content differs: the ordinally smaller path is kept, which is a choice between two
    ///     assemblies, not two copies of one (two packages can ship a same-named, same-versioned
    ///     file). Copies of one file - the usual tie, one per referencing project's output - stay
    ///     quiet. Content is compared only on such a tie, length first.
    /// </summary>
    /// <returns>Whether the tie was recorded.</returns>
    private bool NoteEqualVersionTie(string name, Origin origin, Entry existing, int comparison, string kept, string dropped, Version? version)
    {
        // A build's reference assembly (obj/.../ref) beside its implementation is one assembly in
        // two shapes, not two assemblies.
        if (comparison != 0 || origin != Origin.BuildOutput || existing.Origin != Origin.BuildOutput || SameContent(kept, dropped) || IsReferenceAssembly(kept) || IsReferenceAssembly(dropped))
        {
            return false;
        }

        _equalVersionTieCount++;
        // The line names the files as the records name a tree file, relative to the scan root;
        // the claim's own tie-break above compared the full paths, and both files share the
        // root's prefix, so the choice it made is the one this line describes.
        _equalVersionTies.TryAdd(name, $"{name} {Display(version)}: kept {NameForDiagnostic(kept)}, left out {NameForDiagnostic(dropped)}");
        return true;
    }

    /// <summary>
    ///     The restored package folder a file sits in, or null: walking up from its directory to
    ///     the scan root, the first directory that holds the <c>.nupkg.metadata</c> marker NuGet
    ///     writes into every package it extracts names the folder, which the
    ///     <c>&lt;id&gt;/&lt;version&gt;</c> layout makes an ancestor of every asset a package
    ///     ships (<c>lib/&lt;tfm&gt;/</c>, <c>runtimes/&lt;rid&gt;/lib/&lt;tfm&gt;/</c>,
    ///     <c>analyzers/dotnet/roslyn4.x/cs/</c>). Each directory's answer is kept for the set.
    /// </summary>
    private string? InRestoredPackageFolder(string path)
    {
        var directory = Path.GetDirectoryName(path);
        List<string>? visited = null;
        while (!string.IsNullOrEmpty(directory))
        {
            if (_root is not null && !SafeFileRead.IsWithinRoot(directory, _root))
            {
                break;
            }

            if (_packageFolderByDirectory.TryGetValue(directory, out var markedFolder))
            {
                if (visited is not null)
                {
                    foreach (var visitedDirectory in visited)
                    {
                        _packageFolderByDirectory[visitedDirectory] = markedFolder;
                    }
                }

                return markedFolder;
            }

            visited ??= [];
            visited.Add(directory);
            if (File.Exists(Path.Combine(directory, ".nupkg.metadata")))
            {
                foreach (var visitedDirectory in visited)
                {
                    _packageFolderByDirectory[visitedDirectory] = directory;
                }

                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        if (visited is not null)
        {
            foreach (var visitedDirectory in visited)
            {
                _packageFolderByDirectory[visitedDirectory] = null;
            }
        }

        return null;
    }

    /// <summary>
    ///     Whether the tree's restore output names <paramref name="packageFolder" />: a
    ///     <c>project.assets.json</c> of the tree lists that library under one of its package
    ///     folders, or the restore offers name a file inside it. Only then is the folder a
    ///     restore cache; any version of a package the restore names counts, not only the one
    ///     whose files the deduplicated offers kept.
    /// </summary>
    private bool IsOfferedByRestore(string packageFolder)
    {
        if (RestoreOffers is null)
        {
            return false;
        }

        if (_restoreOffersByPackageFolder.TryGetValue(packageFolder, out var offers))
        {
            return offers;
        }

        offers = NuGetRestoreCache.GetRestoredLibraryDirectories(_scanRoot).Contains(packageFolder)
                 || RestoreOffers.Any(offer => SafeFileRead.IsWithinRoot(offer, packageFolder));
        _restoreOffersByPackageFolder[packageFolder] = offers;
        return offers;
    }

    /// <summary>The path a diagnostic names: root-relative when the set knows the root, else as offered.</summary>
    private string NameForDiagnostic(string path)
    {
        if (_root is null)
        {
            return path;
        }

        try
        {
            return SourceDocumentPaths.RelativePath(_root, Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>Records a skipped runtime implementation file: the count is per file, the examples per name.</summary>
    private void NoteRuntimeImplementation(string name, Version? version)
    {
        _runtimeImplementationCount++;
        _runtimeImplementations.TryAdd(name, $"{name} {Display(version)}");
    }

    /// <summary>
    ///     Whether the assembly names <c>System.Private.CoreLib</c> among its references, as the
    ///     runtime's implementation files do and compiled packages and applications do not. An
    ///     unreadable assembly counts as not naming it, so the version rules decide for it.
    /// </summary>
    private static bool ReferencesCoreLib(PortableExecutableReference reference)
    {
        try
        {
            if (reference.GetMetadata() is not AssemblyMetadata assembly || assembly.GetModules() is not { Length: > 0 } modules)
            {
                return false;
            }

            var reader = modules[0].GetMetadataReader();
            foreach (var handle in reader.AssemblyReferences)
            {
                if (reader.StringComparer.Equals(reader.GetAssemblyReference(handle).Name, CoreLibReferenceName))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Whether the assembly carries <c>ReferenceAssemblyAttribute</c> (metadata only, no implementation); an unreadable file counts as one, so it never adds a note.</summary>
    private static bool IsReferenceAssembly(string path)
    {
        try
        {
            // Only build-output files reach here (NoteEqualVersionTie), so the confined open applies.
            using var stream = SafeFileRead.OpenRead(path);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return true;
            }

            var reader = peReader.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                return true;
            }

            foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var constructor = reader.GetCustomAttribute(handle).Constructor;
                var type = constructor.Kind switch
                {
                    HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                    HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                    _ => default
                };
                var typeName = type.Kind switch
                {
                    HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)type).Name),
                    HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)type).Name),
                    _ => null
                };
                if (typeName == "ReferenceAssemblyAttribute")
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Whether two files hold the same bytes; an unreadable file counts as the same, so it never adds a note.</summary>
    private static bool SameContent(string left, string right)
    {
        try
        {
            // Both sides are build-output files here (NoteEqualVersionTie), so the confined open applies.
            using var leftStream = SafeFileRead.OpenRead(left);
            using var rightStream = SafeFileRead.OpenRead(right);
            return leftStream.Length == rightStream.Length
                   && System.Security.Cryptography.SHA256.HashData(leftStream).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(rightStream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The file name without its assembly extension, as every reference builder keys names.</summary>
    private static string SimpleName(string path) => Path.GetFileNameWithoutExtension(path);

    /// <summary>A missing version (unreadable or not an assembly) loses to any version.</summary>
    private static int Compare(Version? left, Version? right) =>
        left is null ? right is null ? 0 : -1 : right is null ? 1 : left.CompareTo(right);

    private static string Display(Version? version) => version?.ToString() ?? "<unknown version>";

    private static Version? VersionOf(Entry entry)
    {
        if (!entry.VersionRead)
        {
            entry.Version = ReadVersion(entry.Reference) ?? ReadVersion(entry.Key, entry.Origin);
            entry.VersionRead = true;
        }

        return entry.Version;
    }

    /// <summary>
    ///     The assembly version from the file's metadata, opened without blocking the build
    ///     that owns it. The paths callers outside the set name are build-output or
    ///     restore-cache paths, so the confined open applies with the trusted package roots
    ///     allowed.
    /// </summary>
    internal static Version? ReadVersion(string path) => ReadVersion(path, null);

    /// <summary>The assembly version of a package assembly in the NuGet cache, opened with the trusted package roots allowed.</summary>
    internal static Version? ReadRestoredVersion(string path) => ReadVersion(path, Origin.RestoreCache);

    private static Version? ReadVersion(string path, Origin? origin)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = OpenForOrigin(path, origin);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return null;
            }

            var reader = peReader.GetMetadataReader();
            return reader.IsAssembly ? reader.GetAssemblyDefinition().Version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The assembly version of an existing reference (in-memory bundled metadata included).</summary>
    private static Version? ReadVersion(PortableExecutableReference reference)
    {
        try
        {
            return reference.GetMetadata() is AssemblyMetadata assembly && assembly.GetModules() is { Length: > 0 } modules && modules[0].GetMetadataReader() is { IsAssembly: true } reader
                ? reader.GetAssemblyDefinition().Version
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
