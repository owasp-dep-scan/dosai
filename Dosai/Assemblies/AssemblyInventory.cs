using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Depscan.Infrastructure;
using Depscan.Model;

namespace Depscan.Assemblies;

/// <summary>
///     The public-member inventory of the assemblies under a scan path: which files are loaded for
///     inspection, which copy of an assembly is read, and what the report says about the files that
///     were left out or read in part.
/// </summary>
/// <remarks>Every load runs on the caller's thread, so the state here needs no lock.</remarks>
internal sealed class AssemblyInventory
{
    private readonly string _path;
    private readonly ICollection<string> _diagnostics;

    // The root the inventory paths are relative to (issue #155): the inspected directory, or a
    // file's directory, spelled the way every other record spells a tree file.
    private readonly string? _scanRoot;

    // The scanned directory itself (a file's own directory): never the parent of the scan path,
    // which for `--path .` or a bare relative name is empty and probed the current directory
    // (issue #111).
    private readonly string _probeRoot;
    private readonly List<string> _sharedFrameworkDirectories;
    private readonly AssemblyInventoryLosses _losses;
    private List<string> _files = [];
    private bool[] _isManaged = [];
    private Dictionary<string, List<string>>? _filesByIdentity;

    // The file whose members stand for each assembly identity already read.
    private readonly Dictionary<string, string> _readByIdentity = new(StringComparer.Ordinal);

    // One load context per distinct inspected directory, shared by every file in it (issue #76):
    // a fresh context per assembly reloaded each shared dependency once per inspected assembly,
    // and on Windows every LoadFromStream pays an AmsiScanBuffer call. Dependencies still probe
    // this directory first, so sharing changes how many times an assembly is loaded, never which
    // file a reference resolves to.
    private readonly Dictionary<string, InspectionAssemblyLoadContext> _contexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lastFileIndexByDirectory = new(StringComparer.Ordinal);

    // Reference assemblies the load contexts refused, inspected files and dependencies alike
    // (ReferenceAssemblyImage explains why they never reach the runtime loader).
    private readonly HashSet<string> _refusedReferenceAssemblies = new(StringComparer.Ordinal);

    public AssemblyInventory(string path, ICollection<string> diagnostics)
    {
        _path = path;
        _diagnostics = diagnostics;
        _scanRoot = SourceDocumentPaths.Root(path);
        _probeRoot = File.Exists(path)
            ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty
            : Path.GetFullPath(path);
        _sharedFrameworkDirectories = Dosai.GetSharedFrameworkProbingPaths(path);
        _losses = new AssemblyInventoryLosses(RelativeToRoot);
    }

    public List<Method> Read()
    {
        ScopeFiles();
        ProbeImages();
        var methods = new List<Method>();
        // A collectible context stays rooted until Unload: whatever leaves this loop must still
        // release every live directory context, or its in-memory assembly copies stay for the
        // process lifetime (the MCP server runs many scans in one process).
        try
        {
            for (var index = 0; index < _files.Count; index++)
            {
                if (!_isManaged[index])
                {
                    Console.WriteLine($"Info: Skipping native library or non-assembly file: {_files[index]}");
                    continue;
                }

                ReleaseDirectoriesDoneWith(index);
                ReadFile(_files[index], methods);
            }
        }
        finally
        {
            foreach (var context in _contexts.Values)
            {
                context.Unload();
            }

            _contexts.Clear();
        }

        _losses.WriteTo(_diagnostics);
        AddReferenceAssemblyDiagnostic();
        return methods;
    }

    private void ScopeFiles()
    {
        var candidates = Dosai.GetFilesToInspect(_path, Constants.AssemblyExtension, Constants.ExeExtension);
        var scope = AssemblyScope.Scope(_path, candidates, message => Console.Error.WriteLine($"Warning: {message}"));
        _files = scope.Assemblies;
        if (scope.Diagnostic is { } scopeDiagnostic)
        {
            _diagnostics.Add(scopeDiagnostic);
        }

        if (DebugLog.Enabled)
        {
            var basis = scope.Basis(File.Exists(_path), candidates.Count);
            DebugLog.Log($"assembly scoping: kept {_files.Count}, dropped {scope.Dropped} of {candidates.Count} "
                         + $"candidates ({basis})");
        }

        for (var index = 0; index < _files.Count; index++)
        {
            _lastFileIndexByDirectory[DirectoryOf(_files[index])] = index;
        }
    }

    // The first open of a file is where a cold machine waits: real-time antivirus scans a file on
    // its first access, which left this phase at a fifth of one core in the issue #65 run. The
    // image check is that first open and a pure function of the file, so it runs on the worker
    // team up front; the scans overlap, and the read loop reads warm files in its usual order.
    private void ProbeImages()
    {
        var kinds = new ImageKind[_files.Count];
        DedicatedStack.ForEach("Dosai assembly probe", Math.Max(1, Dosai.MaxSymbolAnalysisWorkers), kinds.Length,
            index => kinds[index] = AssemblyImage.Classify(_files[index]));
        _isManaged = kinds.Select(kind => kind == ImageKind.Managed).ToArray();
        // A native library holds no .NET member, so leaving it out loses nothing. A file whose
        // image cannot be read may be a damaged assembly, so it is named.
        for (var index = 0; index < kinds.Length; index++)
        {
            if (kinds[index] == ImageKind.Unreadable)
            {
                _losses.NotRead(_files[index], "not a readable PE image; it is damaged or could not be opened");
            }
        }
    }

    private void ReadFile(string file, List<Method> methods)
    {
        var context = ContextFor(DirectoryOf(file));
        // Per-assembly timing exists only for the debug log, so the loop pays nothing without it.
        var watch = DebugLog.Enabled ? Stopwatch.StartNew() : null;
        var membersBefore = methods.Count;
        try
        {
            var assemblyName = AssemblyName.GetAssemblyName(file);
            if (_readByIdentity.TryGetValue(assemblyName.FullName, out var readFile))
            {
                _losses.SameIdentity(file, readFile);
                return;
            }

            var attempt = TryReadAssembly(file, assemblyName, context);
            if (!attempt.Complete)
            {
                attempt = ReadBestOtherCopy(assemblyName, attempt);
            }

            Publish(attempt, assemblyName, methods);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            LogFailure(file, e);
            Console.WriteLine($"Warning: Skipping assembly {file} as it could not be fully loaded for inspection.");
            Console.WriteLine($"  - Reason: {e.GetType().Name}: {e.Message}");
            _losses.NotRead(file, AssemblyImage.RefusalReason(file, e));
        }
        finally
        {
            // Only assemblies that took over a second get a line; more is noise on large trees.
            if (watch is not null && watch.Elapsed.TotalSeconds >= 1)
            {
                DebugLog.Log(string.Create(CultureInfo.InvariantCulture,
                    $"assembly '{Path.GetFileName(file)}': {methods.Count - membersBefore} members "
                    + $"in {watch.Elapsed.TotalSeconds:F3}s"));
            }
        }
    }

    private void Publish(AssemblyRead attempt, AssemblyName assemblyName, List<Method> methods)
    {
        foreach (var line in attempt.Warnings)
        {
            Console.WriteLine(line);
        }

        methods.AddRange(attempt.Methods);
        _losses.Add(attempt);
        if (attempt.Complete && attempt.Methods.Count == 0)
        {
            _diagnostics.Add($"{RelativeToRoot(attempt.FilePath)} loaded as assembly '{assemblyName.Name}' but gave "
                             + "the inventory no members; it declares none.");
        }

        if (attempt.Identity is not null)
        {
            _readByIdentity[attempt.Identity] = attempt.FilePath;
        }
    }

    // One copy's types and members, read without touching any shared state, so a copy that cannot
    // load completely can be set aside for another one (issue #111). The warnings are kept with
    // the read and printed only for the copy the inventory uses.
    private AssemblyRead TryReadAssembly(string file, AssemblyName assemblyName, InspectionAssemblyLoadContext context)
    {
        var read = new AssemblyRead(file, assemblyName.Name);
        try
        {
            var assembly = LoadInspectedAssembly(file, assemblyName, context);
            new AssemblyMemberReader(assembly, read, _scanRoot).Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            LogFailure(file, e);
            read.NoteLoadFailure(e);
            read.Warnings.Add($"Warning: Skipping assembly {file} as it could not be fully loaded for inspection.");
            read.Warnings.Add($"  - Reason: {e.GetType().Name}: {e.Message}");
        }

        return read;
    }

    // The by-name load stays when it names this file: it is the load the shared context answers
    // from its cache when a neighbour already pulled the assembly in as a dependency (issue #76),
    // and a second by-value copy of every dependency doubled the inspection's heap on large trees.
    // A file renamed after its build, or one whose name differs from its assembly's only in case
    // on a case-sensitive file system, is missed by the probe, so the inspected file itself is
    // loaded instead (issue #155).
    private Assembly LoadInspectedAssembly(
        string file, AssemblyName assemblyName, InspectionAssemblyLoadContext context)
    {
        if (ProbesThisFile(DirectoryOf(file), file, assemblyName) || ProbesThisFile(_probeRoot, file, assemblyName))
        {
            return context.LoadFromAssemblyName(assemblyName);
        }

        return context.LoadWithoutLockingFile(file);
    }

    // Whether the by-name probe's first hit in the directory is the inspected file itself.
    private static bool ProbesThisFile(string directory, string file, AssemblyName assemblyName)
    {
        var candidate = Path.Combine(directory, assemblyName.Name + Constants.AssemblyExtension);
        return SafeFileRead.PathComparer.Equals(candidate, file);
    }

    // The runtime type loader reads one copy of an assembly, and a class library's own bin lacks
    // the packages the application's output carries, so the types that need one cannot load there
    // (issue #111). Every copy is ranked as AssemblyCopies ranks them; a copy that loads
    // completely wins, the earliest in rank, and otherwise the one that reads the most members,
    // the earlier in rank on a tie. A copy replaces the first one only when it reads more. Only
    // copies whose directory holds a reference the first load missed are read (they are the ones
    // that can do better), so a missing shared framework, which no directory holds, costs no
    // second read.
    private AssemblyRead ReadBestOtherCopy(AssemblyName assemblyName, AssemblyRead first)
    {
        AssemblyRead? best = null;
        foreach (var candidate in CopiesInRankOrder(assemblyName).DefaultIfEmpty(first.FilePath))
        {
            var isFirst = SafeFileRead.PathComparer.Equals(candidate, first.FilePath);
            if (!isFirst && !CanResolveMore(candidate, first))
            {
                continue;
            }

            var read = isFirst ? first : TryReadAssembly(candidate, assemblyName, ContextFor(DirectoryOf(candidate)));
            if (best is null || read.IsBetterThan(best))
            {
                best = read;
            }

            if (best.Complete)
            {
                break;
            }
        }

        if (best is null || !best.IsBetterThan(first))
        {
            return first;
        }

        var from = RelativeToRoot(first.FilePath);
        var to = RelativeToRoot(best.FilePath);
        _diagnostics.Add(best.Complete
            ? $"{from} did not load completely; its types were read from the complete copy in {to}."
            : $"{from} did not load completely; the copy in {to} read more of its members and was used.");
        return best;
    }

    // A copy can load more only when its directory holds a reference the first load missed. When
    // the failure named no file, every copy is worth a try.
    private static bool CanResolveMore(string candidate, AssemblyRead first)
    {
        if (first.MissingReferences.Count == 0)
        {
            return true;
        }

        var directory = DirectoryOf(candidate);
        return first.MissingReferences.Any(name =>
            File.Exists(Path.Combine(directory, name + Constants.AssemblyExtension))
            || File.Exists(Path.Combine(directory, name + Constants.ExeExtension)));
    }

    // Every file of the same assembly identity, byte-identical copies together, in the order the
    // IL passes rank them (a PDB beside it, a project's own output, IL-only over ReadyToRun, then
    // tree order), then files of the same identity with other bytes.
    private IEnumerable<string> CopiesInRankOrder(AssemblyName assemblyName)
    {
        // Every managed file's identity is read once, on the first partial load, and only when one
        // happens: a tree where every assembly loads completely never pays for it.
        _filesByIdentity ??= IndexFilesByIdentity();
        if (!_filesByIdentity.TryGetValue(assemblyName.FullName, out var sameIdentity) || sameIdentity.Count < 2)
        {
            return [];
        }

        var collapsed = AssemblyCopies.Collapse(_probeRoot, sameIdentity);
        var groups = collapsed.Groups.ToDictionary(group => group.Analyzed, SafeFileRead.PathComparer);
        return collapsed.Distinct
            .SelectMany(file => groups.TryGetValue(file, out var group) ? new[] { file }.Concat(group.Copies) : [file]);
    }

    private Dictionary<string, List<string>> IndexFilesByIdentity()
    {
        var index = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var position = 0; position < _files.Count; position++)
        {
            if (!_isManaged[position])
            {
                continue;
            }

            try
            {
                var identity = AssemblyName.GetAssemblyName(_files[position]).FullName;
                if (!index.TryGetValue(identity, out var files))
                {
                    index[identity] = files = [];
                }

                files.Add(_files[position]);
            }
            catch (Exception e) when (e is FileLoadException or FileNotFoundException or BadImageFormatException
                                          or IOException)
            {
                // The read loop names this file when it reaches it.
                LogFailure(_files[position], e);
            }
        }

        return index;
    }

    private InspectionAssemblyLoadContext ContextFor(string directory)
    {
        if (!_contexts.TryGetValue(directory, out var context))
        {
            context = new InspectionAssemblyLoadContext([directory, _probeRoot], _sharedFrameworkDirectories,
                refused => _refusedReferenceAssemblies.Add(refused));
            _contexts[directory] = context;
        }

        return context;
    }

    // Unloads every directory context whose files are all behind the loop; called before each file
    // so skipped files (native, same identity) still retire their directory's context. A context
    // is released this way before the async unload window can overlap the next directory.
    private void ReleaseDirectoriesDoneWith(int nextFileIndex)
    {
        var finished = _contexts.Keys
            .Where(directory => _lastFileIndexByDirectory.GetValueOrDefault(directory) < nextFileIndex)
            .ToList();
        foreach (var directory in finished)
        {
            _contexts[directory].Unload();
            _contexts.Remove(directory);
        }
    }

    private void AddReferenceAssemblyDiagnostic()
    {
        if (_refusedReferenceAssemblies.Count == 0)
        {
            return;
        }

        var example = _refusedReferenceAssemblies.Min(StringComparer.Ordinal)!;
        _diagnostics.Add(string.Create(CultureInfo.InvariantCulture,
            $"{_refusedReferenceAssemblies.Count} reference assemblies (ReferenceAssemblyAttribute, such as "
            + $"{RelativeToRoot(example)}) were not loaded for inspection: they carry no implementation and the "
            + $"runtime refuses to load them, so their members are not in the assembly inventory."));
    }

    // A diagnostic names an inspected file the way the records do, relative to the scan root, and
    // never by an absolute path outside it.
    private string RelativeToRoot(string file) =>
        SourceDocumentPaths.UnderScanRoot(_scanRoot, file)?.Relative ?? Path.GetFileName(file);

    private static string DirectoryOf(string file) => Path.GetDirectoryName(file) ?? string.Empty;

    private static void LogFailure(string file, Exception e)
    {
        if (DebugLog.Enabled)
        {
            DebugLog.Log($"assembly '{Path.GetFileName(file)}' failed to load: {e.GetType().Name}: {e.Message}");
        }
    }
}
