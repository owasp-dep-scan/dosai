namespace Depscan;

/// <summary>
///     Resolves the executables for the child processes Dosai itself starts: dotnet for
///     <c>dotnet --list-runtimes</c> and the opt-in restore/build, Rscript for the R native
///     parser. A bare name leaves the choice to the runtime: on Unix, Process.Start looks for a
///     bare file name in the working directory before PATH, and Dosai's working directory is
///     regularly the scanned tree (cdxgen starts it there). A PATH entry of "." or an empty
///     string resolves the same way, and an absolute entry can point into the tree. Every method here
///     returns an absolute path taken only from explicit environment locations outside the
///     excluded roots (the scanned tree, the working directory, the MCP root), or null when
///     nothing qualifies; callers treat null as "do not run" and degrade, never throw.
/// </summary>
public static class SafeProcess
{
    /// <summary>
    ///     Analysis roots that executable resolution must not accept in the current execution
    ///     context. The command that starts an analysis registers its root here, so a probe that
    ///     runs while that analysis is in flight never accepts an executable the tree planted.
    ///     The list-runtimes probe is memoized once per process (its roots live in a
    ///     <c>Lazy</c>), so the first analysis's registration decides the cached answer for the
    ///     whole process; the MCP server's root covers every tree that server can be asked about.
    ///     Registration is additive and scoped, like <see cref="PathExclusions" />.
    /// </summary>
    private static readonly AsyncLocal<IReadOnlyList<string>?> AmbientExcludedRoots = new();

    /// <summary>Registers roots executable resolution must not accept while the returned scope is active.</summary>
    internal static IDisposable ExcludeFromExecutableResolution(params string[] roots)
    {
        var previous = AmbientExcludedRoots.Value;
        AmbientExcludedRoots.Value = previous is { Count: > 0 } ? [.. previous, .. roots] : roots;
        return new RestoreExcludedRoots(previous);
    }

    private sealed class RestoreExcludedRoots(IReadOnlyList<string>? previous) : IDisposable
    {
        public void Dispose() => AmbientExcludedRoots.Value = previous;
    }

    /// <summary>
    ///     The roots the list-runtimes probe excludes executables from: the process working
    ///     directory (cdxgen and npx run Dosai from inside a repository), the analysis root the
    ///     running command registered, and the MCP server's confinement root, which covers every
    ///     later tree the server can be asked about.
    /// </summary>
    internal static IReadOnlyList<string> ProbeExcludedRoots()
    {
        var roots = new List<string>();
        try
        {
            if (Environment.CurrentDirectory.Length > 0)
            {
                roots.Add(Environment.CurrentDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A missing working directory excludes nothing.
        }
        if (AmbientExcludedRoots.Value is { Count: > 0 } ambient)
        {
            roots.AddRange(ambient);
        }
        if (SafeFileRead.CurrentConfinedRoot is { Length: > 0 } confined)
        {
            roots.Add(confined);
        }
        return roots;
    }

    /// <summary>
    ///     Resolves the dotnet executable with <paramref name="excludedRoots" /> (plus the
    ///     roots registered for the current execution context) treated as no-go areas:
    ///     <c>DOTNET_HOST_PATH</c> first, then the host running this process when it is
    ///     dotnet, then dotnet inside <c>DOTNET_ROOT</c>, then the first absolute PATH
    ///     directory outside every excluded root that holds a dotnet executable.
    /// </summary>
    public static string? ResolveDotnet(IReadOnlyCollection<string>? excludedRoots = null) =>
        ResolveDotnet(
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("PATH"),
            MergedExcludedRoots(excludedRoots));

    /// <summary>
    ///     The pure core of <see cref="ResolveDotnet(IReadOnlyCollection{string}?)"/>: every input is a
    ///     parameter so the resolution order stays testable without touching the process
    ///     environment. The host path is honored as the operator's explicit choice; the
    ///     excluded-root rule applies to the DOTNET_ROOT and PATH locations.
    /// </summary>
    public static string? ResolveDotnet(string? hostPath, string? processPath, string? dotnetRoot, string? pathValue, IReadOnlyCollection<string>? excludedRoots)
    {
        if (AbsoluteFile(hostPath) is { } explicitHost)
        {
            return explicitHost;
        }
        if (processPath is not null && IsDotnetHost(processPath) && File.Exists(processPath))
        {
            return processPath;
        }
        if (UsableDirectory(dotnetRoot, excludedRoots) is { } root)
        {
            foreach (var candidate in DotnetCandidates())
            {
                var path = Path.Combine(root, candidate);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }
        return ResolveFromPath(pathValue, excludedRoots, DotnetCandidates());
    }

    /// <summary>
    ///     Resolves an executable by candidate names from the current PATH, searching only
    ///     absolute directories outside the excluded roots. ".", empty and relative entries are
    ///     skipped, so where such an entry would resolve at exec time never matters.
    /// </summary>
    public static string? ResolveFromPath(IReadOnlyList<string> candidateNames, IReadOnlyCollection<string>? excludedRoots = null) =>
        ResolveFromPath(Environment.GetEnvironmentVariable("PATH"), MergedExcludedRoots(excludedRoots), candidateNames);

    /// <summary>The pure core of <see cref="ResolveFromPath(IReadOnlyList{string}, IReadOnlyCollection{string}?)"/>.</summary>
    public static string? ResolveFromPath(string? pathValue, IReadOnlyCollection<string>? excludedRoots, IReadOnlyList<string> candidateNames)
    {
        foreach (var entry in (pathValue ?? string.Empty).Split(Path.PathSeparator))
        {
            if (UsableDirectory(entry, excludedRoots) is not { } directory)
            {
                continue;
            }
            foreach (var candidate in candidateNames)
            {
                var path = Path.Combine(directory, candidate);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }
        return null;
    }

    /// <summary>
    ///     Test seam for the list-runtimes probe: the dotnet resolution with a chosen PATH,
    ///     working directory, analysis root and MCP root, running no process and touching no
    ///     environment. The three roots are what the live probe excludes
    ///     (<see cref="ProbeExcludedRoots" />).
    /// </summary>
    internal static string? ResolveDotnetForProbe(string? pathValue, string? workingDirectory, string? analysisRoot, string? mcpRoot)
    {
        var excluded = new List<string>();
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            excluded.Add(workingDirectory);
        }
        if (!string.IsNullOrEmpty(analysisRoot))
        {
            excluded.Add(analysisRoot);
        }
        if (!string.IsNullOrEmpty(mcpRoot))
        {
            excluded.Add(mcpRoot);
        }
        return ResolveDotnet(hostPath: null, processPath: null, dotnetRoot: null, pathValue, excluded);
    }

    /// <summary>The parameter roots plus whatever the current execution context registered.</summary>
    private static IReadOnlyCollection<string>? MergedExcludedRoots(IReadOnlyCollection<string>? excludedRoots)
    {
        var ambient = AmbientExcludedRoots.Value;
        if (ambient is not { Count: > 0 })
        {
            return excludedRoots;
        }
        if (excludedRoots is not { Count: > 0 })
        {
            return ambient;
        }
        return [.. excludedRoots, .. ambient];
    }

    /// <summary>
    ///     A working directory for child processes that must not run in the scanned tree: the
    ///     temp directory when it exists, else null. A null answer tells the caller to leave the
    ///     parent's directory in place rather than fail the launch; the executable is already an
    ///     absolute path, so the working directory no longer chooses what runs.
    /// </summary>
    public static string? NeutralWorkingDirectory()
    {
        try
        {
            var temp = Path.GetTempPath();
            return Directory.Exists(temp) ? temp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>An existing file at an absolute path, fully qualified; anything else is not usable.</summary>
    private static string? AbsoluteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return null;
        }
        try
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    ///     A PATH or DOTNET_ROOT entry worth searching: absolute, outside every excluded root
    ///     and an existing directory. Relative entries (".", empty, or any path rooted at the
    ///     working directory) are rejected outright, because where they resolve depends on the child's
    ///     working directory at exec time. The excluded-root comparison is physical: the entry
    ///     and every root are resolved through their links first, so an alias of the root (a
    ///     repository reached as /tmp/repo-alias while /tmp is a link) still refuses an entry
    ///     the tree planted.
    /// </summary>
    private static string? UsableDirectory(string? entry, IReadOnlyCollection<string>? excludedRoots)
    {
        if (string.IsNullOrWhiteSpace(entry) || entry is "." or ".." || !Path.IsPathRooted(entry))
        {
            return null;
        }
        string full;
        try
        {
            full = Path.GetFullPath(entry);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
        return !IsInsideAnyExcludedRoot(full, excludedRoots) && Directory.Exists(full) ? full : null;
    }

    /// <summary>
    ///     True when <paramref name="absolutePath" /> lies inside any excluded root, compared in
    ///     the physical form of both sides (every existing component resolved through its
    ///     links). A root that cannot be resolved is still compared in its full-path form, so a
    ///     resolution failure never widens what is accepted. The lexical form is compared too:
    ///     an entry that reaches outside through a link placed inside the root is refused even
    ///     though its physical target has a different prefix, because the tree controls the
    ///     link.
    /// </summary>
    private static bool IsInsideAnyExcludedRoot(string absolutePath, IReadOnlyCollection<string>? excludedRoots)
    {
        if (excludedRoots is not { Count: > 0 })
        {
            return false;
        }
        var physical = SafeFileRead.TryResolvePhysicalPath(absolutePath) ?? absolutePath;
        foreach (var excluded in excludedRoots)
        {
            if (string.IsNullOrWhiteSpace(excluded))
            {
                continue;
            }
            var lexicalRoot = LexicalPath(excluded);
            if (lexicalRoot is not null
                && (SafeFileRead.IsWithinRoot(absolutePath, lexicalRoot) || SafeFileRead.IsWithinRoot(physical, lexicalRoot)))
            {
                return true;
            }
            var physicalRoot = SafeFileRead.TryResolvePhysicalPath(excluded);
            if (physicalRoot is not null && SafeFileRead.IsWithinRoot(physical, physicalRoot))
            {
                return true;
            }
        }
        return false;
    }

    private static string? LexicalPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsDotnetHost(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
    }

    // CreateProcess appends .exe to a bare name on Windows, so the pre-resolution file check
    // has to look for it; other platforms keep the exact name.
    private static string[] DotnetCandidates() => OperatingSystem.IsWindows() ? ["dotnet", "dotnet.exe"] : ["dotnet"];
}
