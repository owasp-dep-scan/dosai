using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Depscan.Infrastructure;

// Real-world scans race with builds, editors, and sync clients: a source file can vanish
// or be locked between enumeration and read. Analysis is best-effort, so unreadable files
// are reported and skipped instead of aborting the whole scan.
internal static partial class SafeFileRead
{
    // Reads that failed in the running command, counted where they are reported: the tree
    // readers' refusals and the discovery walk's unreadable directories. The count lives in a
    // box held by an AsyncLocal (like PathExclusions' scope), so it follows the command onto
    // the worker-team threads, and two commands running side by side in one process (the MCP
    // server, the test host) each see only their own failures. A command opens one scope; an
    // analysis it starts (crypto running the data-flow pass, an MCP tool running several)
    // joins that scope and reads the running total, so no nested analysis empties the count
    // the outer command reports at its end. A failure counted with no scope open has no
    // command to report to and is dropped (the warning on stderr remains).
    internal sealed class ReadFailureBox
    {
        public int Count;
    }

    private static readonly AsyncLocal<ReadFailureBox?> CurrentReadFailures = new();

    internal static void CountReadFailure()
    {
        if (CurrentReadFailures.Value is { } box)
        {
            Interlocked.Increment(ref box.Count);
        }
    }

    /// <summary>
    ///     Opens the running command's read-failure count, or joins the one already open. Only
    ///     the scope that opened it closes it.
    /// </summary>
    internal static ReadFailureScope BeginReadFailureScope()
    {
        if (CurrentReadFailures.Value is { } existing)
        {
            return new ReadFailureScope(existing, owner: false);
        }
        var box = new ReadFailureBox();
        CurrentReadFailures.Value = box;
        return new ReadFailureScope(box, owner: true);
    }

    internal sealed class ReadFailureScope : IDisposable
    {
        private readonly ReadFailureBox box;
        private readonly bool owner;

        internal ReadFailureScope(ReadFailureBox box, bool owner)
        {
            this.box = box;
            this.owner = owner;
        }

        /// <summary>The failures counted so far in the command this scope belongs to.</summary>
        public int Count => Volatile.Read(ref box.Count);

        public void Dispose()
        {
            if (owner)
            {
                CurrentReadFailures.Value = null;
            }
        }
    }

    public static bool TryReadAllText(string path, out string content)
    {
        try
        {
            using var stream = OpenRead(path);
            content = ReadTextCapped(stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CountReadFailure();
            Console.Error.WriteLine($"Warning: skipping unreadable source file {path}: {ex.Message}");
            content = string.Empty;
            return false;
        }
    }

    public static string[]? TryReadAllLines(string path)
    {
        try
        {
            using var stream = OpenRead(path);
            using var reader = new StreamReader(new MemoryStream(ReadCapped(stream), writable: false));
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
            return lines.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CountReadFailure();
            Console.Error.WriteLine($"Warning: skipping unreadable source file {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     The file's bytes as the one confined open sees them: at most the stat size, or
    ///     null when the open or the read fails. Restore-cache assemblies pass their trusted
    ///     package roots as <paramref name="additionalAllowedRoots" /> so the confinement
    ///     check keeps allowing them.
    /// </summary>
    public static byte[]? TryReadAllBytes(string path, IReadOnlyList<string>? additionalAllowedRoots = null)
    {
        try
        {
            using var stream = OpenRead(path, additionalAllowedRoots);
            return ReadCapped(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CountReadFailure();
            return null;
        }
    }

    /// <summary>Decodes the capped bytes the way <see cref="File.ReadAllText" /> does: BOM detection, UTF-8 default.</summary>
    private static string ReadTextCapped(Stream stream)
    {
        var bytes = ReadCapped(stream);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        return reader.ReadToEnd();
    }

    /// <summary>
    ///     At most the stat size of the handle: a device such as /dev/zero reports 0 and
    ///     yields an empty read, so it costs nothing, and a file that grew after the stat
    ///     costs only what the stat saw. A FIFO, a pipe or a socket has no stat size and is
    ///     refused: the scan reads regular tree files, and anything else named like one is
    ///     not content. The bytes are read straight from the handle at explicit offsets, so
    ///     no stream buffering re-reads past the cap.
    /// </summary>
    private static byte[] ReadCapped(Stream stream)
    {
        if (stream is not SafeFileStream)
        {
            throw new IOException("Capped reads need the confined open's stream.");
        }
        var length = stream.Length;
        if (length <= 0)
        {
            return [];
        }
        var buffer = new byte[(int)Math.Min(length, int.MaxValue)];
        // The stream fills across short reads and stops at the stat size; a file that shrank
        // between the stat and the read decodes what is there.
        var read = stream.Read(buffer, 0, buffer.Length);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>
    ///     The one open every tree read goes through. On Unix the descriptor is taken from
    ///     libc <c>open</c> with <c>O_NONBLOCK</c>, so a FIFO named like a source file cannot
    ///     block the scan, and the read caps at the stat size, so a device reached through a
    ///     symlink costs nothing. While a confinement scope (<see cref="ConfineTo" />) is
    ///     active, the open is only granted when the handle provably names a file inside the
    ///     physically resolved confinement root (or inside one of
    ///     <paramref name="additionalAllowedRoots" />, for reads that legitimately leave the
    ///     tree such as restore-cache assemblies from a trusted package folder). Linux reads
    ///     the descriptor's true path from /proc/self/fd and Windows asks
    ///     GetFinalPathNameByHandleW, both of which report where the opened handle actually
    ///     points; macOS cannot ask a descriptor for its path portably, so there the file is
    ///     opened through a component walk from the confinement root with O_NOFOLLOW, which
    ///     fails closed when any component was swapped for a link during the walk. A file
    ///     swapped after its argument was checked is therefore refused at the open, where the
    ///     check and the read are one operation; the refusal names the requested path only,
    ///     never the resolved outside location.
    /// </summary>
    public static Stream OpenRead(string path, IReadOnlyList<string>? additionalAllowedRoots = null)
    {
        var confinedRoot = CurrentConfinedRoot;
        string? resolved = null;
        if (confinedRoot is not null)
        {
            resolved = TryResolvePhysicalPath(path);
            if (!IsAllowedWhileConfined(resolved, confinedRoot, additionalAllowedRoots))
            {
                throw new UnauthorizedAccessException($"Refusing to read '{path}': the file resolves outside the confinement root.");
            }
        }
        var walked = OperatingSystem.IsMacOS() && confinedRoot is not null && resolved is not null;
        var handle = walked
            ? OpenWalkedFromRoot(confinedRoot!, resolved!, additionalAllowedRoots)
            : OpenHandle(path);
        try
        {
            if (confinedRoot is not null && !walked)
            {
                if (!NamesResolvedLocation(handle, resolved))
                {
                    throw new UnauthorizedAccessException($"Refusing to read '{path}': the file resolves outside the confinement root.");
                }
            }
            // A SafeFileStream over the handle, never a FileStream built from the handle:
            // the handle-based FileStream returned zero reads on seek-back after EOF on
            // macOS (a PEReader seeked back after its metadata pass and read nothing), while
            // RandomAccess at explicit offsets reads the same file correctly, so the stream
            // reads only through RandomAccess.
            return new SafeFileStream(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Opens the resolved file by walking one component at a time from the confinement
    ///     root (or the additional allowed root that contains it) with O_NOFOLLOW: a symlink
    ///     planted at any component during the walk fails the open with ELOOP, so the handle
    ///     is inside the walking root by construction. The physical path carries no links
    ///     that were not re-planted mid-walk, so an in-root symlinked file keeps working
    ///     (its resolved location walks the real file).
    /// </summary>
    private static SafeFileHandle OpenWalkedFromRoot(string confinedRoot, string resolved, IReadOnlyList<string>? additionalAllowedRoots)
    {
        var walkingRoot = confinedRoot;
        if (!IsWithinRoot(resolved, confinedRoot))
        {
            // Only an additional allowed root holds this file, and those are trusted locations.
            walkingRoot = additionalAllowedRoots!
                .Select(root => TryResolvePhysicalPath(root) ?? root)
                .First(candidate => IsWithinRoot(resolved, candidate));
        }

        var relative = Path.GetRelativePath(walkingRoot, resolved);
        var rootDescriptor = Native.OpenDirectoryDescriptor(walkingRoot);
        try
        {
            // Every component gets its own descriptor, so ownership passes to the returned
            // handle only after the walk is complete; the root descriptor stays the caller's.
            var current = rootDescriptor;
            var currentIsOwned = false;
            try
            {
                foreach (var component in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                {
                    if (component.Length == 0)
                    {
                        continue;
                    }
                    var next = Native.OpenAt(current, component, Native.OpenWalkedFlags);
                    if (next < 0)
                    {
                        throw new IOException(Marshal.GetLastPInvokeError() == Native.SymlinkLoop
                            ? "a path component was swapped for a link during the read"
                            : $"open failed with errno {Marshal.GetLastPInvokeError()}");
                    }
                    if (currentIsOwned)
                    {
                        Native.CloseDescriptor(current);
                    }
                    current = next;
                    currentIsOwned = true;
                }
                var handle = new SafeFileHandle(current, ownsHandle: true);
                currentIsOwned = false;
                return handle;
            }
            finally
            {
                if (currentIsOwned)
                {
                    Native.CloseDescriptor(current);
                }
            }
        }
        finally
        {
            Native.CloseDescriptor(rootDescriptor);
        }
    }

    /// <summary>True when the resolved location is the confinement root or under it, or under one of the additional allowed roots. A path that cannot be resolved is not allowed.</summary>
    private static bool IsAllowedWhileConfined(string? resolved, string confinedRoot, IReadOnlyList<string>? additionalAllowedRoots)
    {
        if (resolved is null)
        {
            return false;
        }
        if (IsWithinRoot(resolved, confinedRoot))
        {
            return true;
        }
        if (additionalAllowedRoots is not null)
        {
            foreach (var allowedRoot in additionalAllowedRoots)
            {
                if (TryResolvePhysicalPath(allowedRoot) is { } resolvedRoot && IsWithinRoot(resolved, resolvedRoot))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    ///     True when the opened handle names <paramref name="resolved" />, the location the
    ///     requested path resolved to just before the open: Linux reads the descriptor's path
    ///     from /proc/self/fd and Windows asks GetFinalPathNameByHandleW. A mismatch is a swap
    ///     between the resolution and the open, and refuses the read. macOS never gets here:
    ///     it opens through the O_NOFOLLOW component walk instead.
    /// </summary>
    private static bool NamesResolvedLocation(SafeFileHandle handle, string? resolved)
    {
        if (resolved is null)
        {
            return false;
        }
        var addRefSucceeded = false;
        try
        {
            handle.DangerousAddRef(ref addRefSucceeded);
            string? handlePath = null;
            if (OperatingSystem.IsLinux())
            {
                handlePath = new FileInfo(string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{handle.DangerousGetHandle().ToInt64()}")).LinkTarget;
            }
            else if (OperatingSystem.IsWindows())
            {
                handlePath = Native.GetFinalPath(handle);
            }
            return handlePath is not null
                && string.Equals(TryResolvePhysicalPath(handlePath) ?? handlePath, resolved, PathComparison);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (addRefSucceeded)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    ///     Opens <paramref name="path" /> for reading without blocking on special files: on
    ///     Unix through libc <c>open</c> with <c>O_RDONLY | O_NONBLOCK | O_CLOEXEC |
    ///     O_NOCTTY</c> (the constants differ between Linux and macOS), on Windows through
    ///     <see cref="File.OpenHandle" /> with anything that is not a disk file refused.
    ///     The handle owns the descriptor; the caller closes it.
    /// </summary>
    private static SafeFileHandle OpenHandle(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!Native.IsDiskFile(handle))
            {
                handle.Dispose();
                throw new IOException("not a regular disk file");
            }
            return handle;
        }

        var descriptor = Native.OpenNonBlocking(path);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw error == Native.NotFound
                ? new FileNotFoundException("the file does not exist", path)
                : new IOException($"open failed with errno {error}");
        }
        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    /// <summary>
    ///     The libc and kernel32 calls of the one open, with the per-OS branches side by
    ///     side. The Unix open constants differ between Linux and macOS and are written as
    ///     their documented values, never as a single hard-coded number. The identity of a
    ///     macOS descriptor comes from non-variadic libc <c>fstat</c> and <c>stat</c> (device
    ///     and inode only; on Apple silicon a variadic call such as F_GETPATH passes its
    ///     arguments on the stack, which a fixed-arity P/Invoke cannot satisfy).
    /// </summary>
    internal static partial class Native
    {
        private const int OpenReadOnly = 0x0000;
        public const int NotFound = 2; // ENOENT
        private const int Interrupted = 4; // EINTR
        /// <summary>ELOOP: 62 on macOS, 40 on Linux (the kernel's errno numbering is architecture-independent).</summary>
        public static int SymlinkLoop => OperatingSystem.IsLinux() ? 40 : 62;
        public const int FileTypeDisk = 1;

        /// <summary>The running Unix's O_NOFOLLOW: 0x20000 on the Linux architectures using the
        /// asm-generic numbering, 0x8000 on arm, arm64 and ppc64le (their uapi headers keep the
        /// AArch32 numbering: the kernel's arch/arm64 and arch/powerpc uapi fcntl.h define
        /// O_DIRECTORY and O_NOFOLLOW as 1&lt;&lt;14 and 1&lt;&lt;15), 0x0100 on macOS.</summary>
        private static int NoFollow => OperatingSystem.IsLinux()
            ? RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Ppc64le ? 0x8000 : 0x20000
            : 0x0100;

        /// <summary>O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOCTTY for the running Unix. The
        /// values differ between the two: on Linux 0x800/0x80000/0x100, on macOS 0x4/0x1000000/0x20000.
        /// These three come from asm-generic/fcntl.h and arm64 takes them from there too, so
        /// they are the same on every architecture .NET runs on. Linux spells O_NOCTTY as
        /// octal 0400, which is 0x100; the literal once read 0x0400, octal 02000, which is
        /// O_APPEND.</summary>
        private static int OpenFlags => OperatingSystem.IsLinux()
            ? OpenReadOnly | 0x0800 /* O_NONBLOCK */ | 0x80000 /* O_CLOEXEC */ | 0x0100 /* O_NOCTTY */
            : OpenReadOnly | 0x0004 /* O_NONBLOCK */ | 0x1000000 /* O_CLOEXEC */ | 0x20000 /* O_NOCTTY */;

        /// <summary>The open flags of the confinement walk: the plain ones plus O_NOFOLLOW, which fails a component that was swapped for a symlink.</summary>
        public static int OpenWalkedFlags => OpenFlags | NoFollow;

        public static int OpenNonBlocking(string path)
        {
            while (true)
            {
                var descriptor = Open(path, OpenFlags);
                if (descriptor >= 0 || Marshal.GetLastPInvokeError() != Interrupted)
                {
                    return descriptor;
                }
            }
        }

        public static int OpenDirectoryDescriptor(string directory)
        {
            // O_DIRECTORY keeps the walking root from being swapped for a file. Linux's value
            // is architecture-dependent: arm, arm64 and ppc64le keep the AArch32 numbering 0x4000 while
            // the asm-generic architectures use 0x10000 (the same uapi header split as
            // O_NOFOLLOW above); macOS is 0x100000.
            var linuxDirectory = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Ppc64le ? 0x4000 : 0x10000;
            var flags = OpenFlags | (OperatingSystem.IsLinux() ? linuxDirectory : 0x100000);
            return OpenInterruptTolerant(directory, flags);
        }

        public static int OpenAt(int descriptor, string name, int flags)
        {
            while (true)
            {
                var opened = OpenAtCore(descriptor, name, flags);
                if (opened >= 0 || Marshal.GetLastPInvokeError() != Interrupted)
                {
                    return opened;
                }
            }
        }

        private static int OpenInterruptTolerant(string path, int flags)
        {
            while (true)
            {
                var descriptor = Open(path, flags);
                if (descriptor >= 0 || Marshal.GetLastPInvokeError() != Interrupted)
                {
                    return descriptor;
                }
            }
        }

        public static void CloseDescriptor(int descriptor) => Close(descriptor);

        [LibraryImport("libc", SetLastError = true, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Open(string path, int flags);

        [LibraryImport("libc", SetLastError = true, EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int OpenAtCore(int descriptor, string path, int flags);

        [LibraryImport("libc", SetLastError = true, EntryPoint = "close")]
        private static partial int Close(int descriptor);

        /// <summary>True when the handle names a regular disk file.</summary>
        public static bool IsDiskFile(SafeFileHandle handle) => GetFileType(handle) == FileTypeDisk;

        /// <summary>GetFinalPathNameByHandleW with the device prefixes removed, or null.</summary>
        public static string? GetFinalPath(SafeFileHandle handle)
        {
            var length = GetFinalPathNameByHandle(handle, [], 0, 0);
            if (length <= 0)
            {
                return null;
            }
            var buffer = new char[length];
            length = GetFinalPathNameByHandle(handle, buffer, buffer.Length, 0);
            if (length <= 0)
            {
                return null;
            }
            var path = new string(buffer, 0, length);
            // \\?\C:\... and \\?\UNC\server\share\... are the device forms the query answers in.
            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            {
                return @"\\" + path[8..];
            }
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        }

        /// <summary>Reads at the descriptor's own position: RandomAccess.Read with an explicit offset does not honor the offset for a foreign SafeFileHandle (its reads advance the descriptor position instead), so the confined stream reads sequentially and seeks with lseek.</summary>
        public static int ReadFromDescriptor(SafeFileHandle handle, Span<byte> buffer)
        {
            var addRefSucceeded = false;
            handle.DangerousAddRef(ref addRefSucceeded);
            try
            {
                var descriptor = (int)handle.DangerousGetHandle();
                return Read(descriptor, buffer);
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        public static unsafe int Read(int descriptor, Span<byte> buffer)
        {
            while (true)
            {
                fixed (byte* bufferPointer = buffer)
                {
                    var read = Read(descriptor, (nint)bufferPointer, (nuint)buffer.Length);
                    if (read >= 0 || Marshal.GetLastPInvokeError() != Interrupted)
                    {
                        return read >= 0 ? (int)read : throw new IOException($"read failed with errno {Marshal.GetLastPInvokeError()}");
                    }
                }
            }
        }

        /// <summary>Positions the descriptor absolutely; returns the position the kernel reports.</summary>
        public static long SeekDescriptor(SafeFileHandle handle, long offset)
        {
            var addRefSucceeded = false;
            handle.DangerousAddRef(ref addRefSucceeded);
            try
            {
                var descriptor = (int)handle.DangerousGetHandle();
                var position = Lseek(descriptor, offset, 0 /* SEEK_SET */);
                return position >= 0 ? position : throw new IOException($"lseek failed with errno {Marshal.GetLastPInvokeError()}");
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        [LibraryImport("libc", SetLastError = true, EntryPoint = "read")]
        private static partial nint Read(int descriptor, nint buffer, nuint count);

        [LibraryImport("libc", SetLastError = true, EntryPoint = "lseek")]
        private static partial long Lseek(int descriptor, long offset, int whence);

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial int GetFileType(SafeFileHandle handle);

        [LibraryImport("kernel32", SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int GetFinalPathNameByHandle(SafeFileHandle handle, char[] buffer, int length, int flags);
    }


    /// <summary>
    ///     Recursive file enumeration that survives hostile trees: an unreadable, over-long, or
    ///     disappearing subtree is reported, skipped, and enumeration continues with its
    ///     siblings, so only the offending subtree is lost instead of everything after it.
    ///     Analysis inputs can be anywhere - including shared temp directories - so discovery
    ///     must never crash the scan. Symbolic links and junctions are followed, because linked
    ///     source and dependency directories are a normal repository layout and skipping them
    ///     would silently drop results; a link that re-enters an already visited directory is
    ///     skipped instead, so cycles terminate. The exception is a confinement scope
    ///     (<see cref="ConfineTo" />): while one is active, a link whose final target resolves
    ///     outside the confined root is skipped, so the walk cannot leave the root through it.
    ///     Enumeration is lazy per directory: callers filter as they go and never hold a whole
    ///     tree in memory. Callers with a diagnostics channel pass <paramref name="reportDiagnostic" />;
    ///     the default writes a console warning to stderr, keeping stdout free for the MCP
    ///     server's JSON-RPC stream. Files and directories excluded by the active
    ///     <see cref="PathExclusions" /> scope are skipped.
    /// </summary>
    public static IEnumerable<string> EnumerateAllFilesSafe(string root, string searchPattern = "*.*", Action<string>? reportDiagnostic = null)
    {
        // An iterator body, so the visited-directory and reported-message sets are rebuilt on
        // every enumeration; captured state would make a second pass over the same enumerable
        // return nothing.
        NoteWalk(root);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var report = reportDiagnostic ?? ReportToStandardError;
        // One report per distinct message: a hostile directory is a single fact, and several
        // discovery passes walk the same tree.
        foreach (var file in EnumerateDirectory(new DirectoryInfo(root), searchPattern, message =>
        {
            if (reported.Add(message)) report(message);
        }, new HashSet<string>(PathComparer), depth: 0))
        {
            yield return file;
        }
    }

    /// <summary>
    ///     <see cref="EnumerateAllFilesSafe" /> with the walk remembered for the run: the first
    ///     caller of a (root, pattern) pair lists the tree, and every later caller of the same
    ///     pair reads that frozen list. A methods run used to walk the scan root once per reader
    ///     per pattern - 46 walks of a two-file app whose neighbor is a node_modules of a thousand
    ///     packages (issue #152) - and every walk paid the full directory listing again. The
    ///     frozen list is immutable, so callers that held the result of their own
    ///     <c>ToList()</c> keep working, and callers that iterated lazily now see one
    ///     materialization instead. The cache lives for the running command: the MCP server
    ///     clears it between tool calls (<see cref="ResetInventory" />), exactly like the other
    ///     per-root caches.
    /// </summary>
    public static IReadOnlyList<string> EnumerateTreeFiles(string root, string searchPattern = "*.*", Action<string>? reportDiagnostic = null)
    {
        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return EnumerateAllFilesSafe(root, searchPattern, reportDiagnostic).ToList();
        }

        // "tree" and "tree/" are one root: readers that trim the separator and readers that
        // keep it must share one walk.
        fullRoot = Path.TrimEndingDirectorySeparator(fullRoot);
        var key = (fullRoot, searchPattern);
        lock (InventoryLock)
        {
            if (InventoryByRootAndPattern.TryGetValue(key, out var cached))
            {
                // The later caller's diagnostics channel sees what its own walk would have
                // reported: the messages the walk produced are replayed to it, so a slice
                // that names its unreadable directories keeps naming them (review of issue
                // #152).
                cached.Replay(reportDiagnostic);
                return cached;
            }
        }

        // Computed outside the lock, so two commands (or two worker threads) do not serialize
        // their walks behind one another; a rare duplicate walk inserts the winner and both
        // callers see the same answer. The messages the walk reports are remembered beside the
        // list, for the replays above.
        var reported = new List<string>();
        var excludedBefore = DebugLog.ExcludedTotals;
        var walked = EnumerateAllFilesSafe(root, searchPattern, message =>
        {
            reported.Add(message);
            reportDiagnostic?.Invoke(message);
        }).ToList();
        var excludedAfter = DebugLog.ExcludedTotals;
        var remembered = new RememberedWalk(walked, reported, excludedAfter.Directories - excludedBefore.Directories, excludedAfter.Files - excludedBefore.Files);
        lock (InventoryLock)
        {
            InventoryByRootAndPattern.TryAdd(key, remembered);
            return InventoryByRootAndPattern[key];
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> WalkCounts = new(PathComparer);

    private static void NoteWalk(string root)
    {
        try
        {
            WalkCounts.AddOrUpdate(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), 1, (_, count) => count + 1);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    /// <summary>How many times the tree below <paramref name="root" /> was listed in this process; the tests that pin the walks-per-command count read it.</summary>
    internal static int WalkCountFor(string root) =>
        WalkCounts.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), out var count) ? count : 0;

    /// <summary>The frozen list of one walk, with the messages it reported, replayed to every later caller of the same (root, pattern) pair.</summary>
    private sealed class RememberedWalk(List<string> files, List<string> reported, long excludedDirectories, long excludedFiles) : IReadOnlyList<string>
    {
        private readonly List<string> _files = files;
        private readonly List<string> _reported = reported;
        private readonly long _excludedDirectories = excludedDirectories;
        private readonly long _excludedFiles = excludedFiles;

        public int Count => _files.Count;
        public string this[int index] => _files[index];

        public IEnumerator<string> GetEnumerator() => _files.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        internal void Replay(Action<string>? reportDiagnostic)
        {
            // The caller's --debug discovery line reports what --exclude removed from the list
            // it reads, so a later reader of the remembered walk sees the same counts the walk
            // had.
            DebugLog.NoteExcluded(_excludedDirectories, _excludedFiles);
            if (reportDiagnostic is null)
            {
                return;
            }

            foreach (var message in _reported)
            {
                reportDiagnostic(message);
            }
        }
    }

    private static readonly Lock InventoryLock = new();
    private static readonly Dictionary<(string Root, string Pattern), RememberedWalk> InventoryByRootAndPattern = new(new InventoryKeyEqualityComparer());

    /// <summary>Forgets every remembered walk. The MCP server calls it per tool call; a long-lived process must see a tree its user has since changed.</summary>
    internal static void ResetInventory()
    {
        lock (InventoryLock)
        {
            InventoryByRootAndPattern.Clear();
            OutsideRootMemos.Clear();
        }
    }

    private static readonly AsyncLocal<int> InventoryScopeDepth = new();

    /// <summary>
    ///     Marks one analysis entry point. The outermost scope of a call chain forgets the
    ///     remembered walks, like <see cref="ResetInventory" />; an entry point nested inside
    ///     another (crypto runs the methods and data-flow analyses of the same tree, each on a
    ///     dedicated thread that inherits the caller's execution context) keeps them, so the
    ///     tree is listed once per command instead of once per nested analysis (issue #152).
    ///     The depth is per call chain, not process-wide: two unrelated analyses running side
    ///     by side each reset at their own start, as they did before.
    /// </summary>
    internal static IDisposable BeginInventoryScope()
    {
        var previous = InventoryScopeDepth.Value;
        if (previous == 0)
        {
            ResetInventory();
        }
        InventoryScopeDepth.Value = previous + 1;
        return new InventoryScope(previous);
    }

    private sealed class InventoryScope(int previousDepth) : IDisposable
    {
        public void Dispose() => InventoryScopeDepth.Value = previousDepth;
    }

    private static readonly Dictionary<string, OutsideRootMemo> OutsideRootMemos = new(PathComparer);

    /// <summary>
    ///     The <see cref="OutsideRootMemo" /> of one root, shared by every discovery pass of the
    ///     running command and cleared with the remembered walks. Each pass used to build its
    ///     own, so no answer was ever asked twice from the same memo.
    /// </summary>
    internal static OutsideRootMemo OutsideRootMemoFor(string root)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (InventoryLock)
        {
            if (!OutsideRootMemos.TryGetValue(key, out var memo))
            {
                memo = new OutsideRootMemo(key);
                OutsideRootMemos[key] = memo;
            }
            return memo;
        }
    }

    /// <summary>The root compares the way the file system decides path equality; the pattern compares ordinally (callers pass literals).</summary>
    private sealed class InventoryKeyEqualityComparer : IEqualityComparer<(string Root, string Pattern)>
    {
        public bool Equals((string Root, string Pattern) left, (string Root, string Pattern) right) =>
            string.Equals(left.Pattern, right.Pattern, StringComparison.Ordinal) && string.Equals(left.Root, right.Root, PathComparison);

        public int GetHashCode((string Root, string Pattern) key)
        {
            unchecked
            {
                return (PathComparer.GetHashCode(key.Root) * 397) ^ StringComparer.Ordinal.GetHashCode(key.Pattern);
            }
        }
    }

    /// <summary>
    ///     One directory's files, lazily: the confinement-aware, exclusion-aware,
    ///     name-ordered walk the tree readers share. The root's own files only.
    /// </summary>
    public static IEnumerable<string> EnumerateTopLevelFilesSafe(string root, string searchPattern = "*.*", Action<string>? reportDiagnostic = null)
    {
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var report = reportDiagnostic ?? ReportToStandardError;
        List<FileInfo> fileEntries;
        try
        {
            fileEntries = new DirectoryInfo(root).EnumerateFiles(searchPattern, SearchOption.TopDirectoryOnly)
                .OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathTooLongException or DirectoryNotFoundException)
        {
            CountReadFailure();
            report($"Skipping unreadable directory {new DirectoryInfo(root).FullName}: {ex.Message}");
            yield break;
        }
        foreach (var file in fileEntries)
        {
            if (PathExclusions.IsExcluded(file.FullName, isDirectory: false))
            {
                DebugLog.NoteExcluded(isDirectory: false);
                continue;
            }
            if (LeavesConfinement(file))
            {
                report($"Skipping {file.FullName}: its link target resolves outside the confinement root.");
                continue;
            }
            yield return file.FullName;
        }
    }

    private const int MaxEnumerationDepth = 128;
    private const int MaxRememberedWarnings = 1024;
    /// <summary>Path equality as the file system decides it: case-sensitive on Linux, not on Windows or macOS.</summary>
    internal static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    internal static readonly StringComparison PathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    private static readonly HashSet<string> ReportedWarnings = new(StringComparer.Ordinal);

    // Every discovery pass builds its own reporter, so process-wide de-duplication is what keeps
    // one unreadable directory from printing once per pass. Bounded so a tree full of distinct
    // failures cannot grow the set without limit.
    private static void ReportToStandardError(string message)
    {
        lock (ReportedWarnings)
        {
            if (ReportedWarnings.Count < MaxRememberedWarnings && !ReportedWarnings.Add(message))
            {
                return;
            }
        }
        Console.Error.WriteLine($"Warning: {message}");
    }

    /// <summary>
    ///     Confinement root the MCP server sets for its whole request loop, in the same ambient
    ///     style as <see cref="PathExclusions" />: the walk stays free of links that leave this
    ///     root, and every other caller enumerates exactly as before.
    /// </summary>
    private static readonly AsyncLocal<string?> ConfinedRootScope = new();

    /// <summary>The confinement root active in the current execution context, or null when none is set.</summary>
    internal static string? CurrentConfinedRoot => ConfinedRootScope.Value;

    /// <summary>
    ///     While the returned scope is active, <see cref="EnumerateAllFilesSafe" /> does not
    ///     follow a symbolic link or junction whose final target resolves outside
    ///     <paramref name="root" />: the link itself is skipped and reported like an excluded
    ///     entry. Links whose target stays inside the root keep being followed, and without a
    ///     scope every link keeps being followed, so scans of linked trees are unchanged. The
    ///     scope flows to the analysis threads through the execution context, like
    ///     <see cref="PathExclusions" />.
    /// </summary>
    internal static IDisposable ConfineTo(string root)
    {
        var resolvedRoot = TryResolvePhysicalPath(root) ?? Path.GetFullPath(root);
        var previous = ConfinedRootScope.Value;
        ConfinedRootScope.Value = resolvedRoot;
        return new ConfinementScope(previous);
    }

    private sealed class ConfinementScope(string? previous) : IDisposable
    {
        public void Dispose() => ConfinedRootScope.Value = previous;
    }

    /// <summary>
    ///     True when <paramref name="entry" /> is a link whose final target resolves outside the
    ///     active confinement root, or a link whose target cannot be resolved at all. False when
    ///     no scope is active, when the entry is not a link, or when its target stays inside.
    /// </summary>
    private static bool LeavesConfinement(FileSystemInfo entry)
    {
        var root = ConfinedRootScope.Value;
        // Enumeration fills the attributes, so a plain file or directory costs no extra call.
        if (root is null || (entry.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        try
        {
            var target = entry.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null)
            {
                return false;
            }

            // The target string can still name symlinked ancestors (a target written as
            // /var/... on macOS, where /var is a link), so it is resolved through the same
            // component walk before the comparison.
            var resolvedTarget = TryResolvePhysicalPath(target.FullName);
            return resolvedTarget is null || !IsWithinRoot(resolvedTarget, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    ///     True when <paramref name="candidate" /> is <paramref name="root" /> itself or lies
    ///     under it, compared the way the file system decides path case. Both paths must already
    ///     be resolved (<see cref="TryResolvePhysicalPath" />).
    /// </summary>
    internal static bool IsWithinRoot(string candidate, string root)
    {
        candidate = WithoutTrailingSeparators(candidate);
        root = WithoutTrailingSeparators(root);
        // A file-system root keeps its separator ("/", "C:\"), and everything lies under it.
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.Equals(root, PathComparison)
            || candidate.StartsWith(rootWithSeparator, PathComparison);
    }

    private static string WithoutTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        var length = path.Length;
        while (length > root.Length && (path[length - 1] == Path.DirectorySeparatorChar || path[length - 1] == Path.AltDirectorySeparatorChar))
        {
            length--;
        }
        return path[..length];
    }

    /// <summary>
    ///     True when the physical location of <paramref name="path" /> (every existing
    ///     component resolved through its links) lies outside the physical location of
    ///     <paramref name="root" />. A path that cannot be resolved counts as inside, which
    ///     keeps the historical behaviour. <paramref name="physicalRoot" /> is
    ///     the root's resolved form when the caller already has it.
    /// </summary>
    internal static bool IsOutsideRootPhysically(string path, string root, string? physicalRoot = null)
    {
        var physicalPath = TryResolvePhysicalPath(path);
        if (physicalPath is null)
        {
            return false;
        }
        physicalRoot ??= TryResolvePhysicalPath(root);
        return physicalRoot is null || !IsWithinRoot(physicalPath, physicalRoot);
    }

    /// <summary>
    ///     Discovery-filter answers of <see cref="IsOutsideRootPhysically" /> for one root,
    ///     remembered by path: one methods run asked the same assembly three times (once per
    ///     discovery pass), and each answer resolved every path component down from the file
    ///     system root, which on a built tree was a third of the discovery time (issue #150).
    ///     The open itself proves the handle per read, so a link swapped after the answer was
    ///     remembered is still refused at the read; this memo only spares the walk's own
    ///     filtering. The confinement walk never uses it - its check decides where the walk
    ///     may descend, so it must look at the directory as it is now.
    /// </summary>
    internal sealed class OutsideRootMemo(string root)
    {
        private readonly string? _physicalRoot = TryResolvePhysicalPath(root);
        private readonly Dictionary<string, bool> _answers = new(PathComparer);
        private readonly Lock _lock = new();

        public bool IsOutside(string path)
        {
            lock (_lock)
            {
                if (_answers.TryGetValue(path, out var cached))
                {
                    return cached;
                }

                var answer = IsOutsideRootPhysically(path, root, _physicalRoot);
                _answers[path] = answer;
                return answer;
            }
        }
    }

    /// <summary>
    ///     Fully resolved form of <paramref name="path" />: every existing component is
    ///     substituted with its final link target, walking down from the path root, and
    ///     components past the first missing one are kept as written - they cannot be links yet,
    ///     which is the "deepest existing ancestor" rule for paths that do not exist. A
    ///     substitution can introduce ancestors that are themselves links, so the walk restarts
    ///     over the substituted string; the restart budget turns a link cycle into a failure
    ///     instead of a loop. Returns null when resolution fails, so callers treat the path as
    ///     unreachable rather than propagating a file-system exception.
    /// </summary>
    internal static string? TryResolvePhysicalPath(string path)
    {
        try
        {
            var current = Path.GetFullPath(path);
            for (var attempts = 0; attempts < MaxLinkResolutionAttempts; attempts++)
            {
                var (walked, substituted) = WalkComponentsOnce(current);
                if (!substituted)
                {
                    return walked;
                }
                current = walked;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private const int MaxLinkResolutionAttempts = 32;

    /// <summary>
    ///     One component walk: every existing component is checked for being a link, and the
    ///     first substitution ends the walk early with the substituted target plus the segments
    ///     that came after it; the caller re-walks that string (a substitution can name
    ///     symlinked ancestors of its own, like /var on macOS).
    /// </summary>
    private static (string Walked, bool Substituted) WalkComponentsOnce(string path)
    {
        var root = Path.GetPathRoot(path) ?? path;
        var resolved = root;
        var missing = false;
        var position = root.Length;
        while (position < path.Length)
        {
            while (position < path.Length && (path[position] == Path.DirectorySeparatorChar || path[position] == Path.AltDirectorySeparatorChar))
            {
                position++;
            }
            var start = position;
            while (position < path.Length && path[position] != Path.DirectorySeparatorChar && path[position] != Path.AltDirectorySeparatorChar)
            {
                position++;
            }
            if (position == start)
            {
                break;
            }

            var segment = path[start..position];
            resolved = Path.Combine(resolved, segment);
            if (missing)
            {
                continue;
            }

            if (Directory.Exists(resolved))
            {
                var directoryTarget = new DirectoryInfo(resolved).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (directoryTarget is not null && !string.Equals(directoryTarget, resolved, PathComparison))
                {
                    return (AppendRemainder(directoryTarget, path[position..]), true);
                }
            }
            else if (File.Exists(resolved))
            {
                var fileTarget = new FileInfo(resolved).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (fileTarget is not null && !string.Equals(fileTarget, resolved, PathComparison))
                {
                    return (AppendRemainder(fileTarget, path[position..]), true);
                }
            }
            else
            {
                missing = true;
            }
        }
        return (resolved, false);
    }

    private static string AppendRemainder(string target, string remainder)
    {
        if (remainder.Length == 0)
        {
            return target;
        }
        return target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + remainder;
    }

    private static IEnumerable<string> EnumerateDirectory(DirectoryInfo directory, string searchPattern, Action<string> report, HashSet<string> visited, int depth)
    {
        if (depth > MaxEnumerationDepth)
        {
            report($"Directory enumeration depth limit reached at {directory.FullName}; deeper files are skipped.");
            yield break;
        }

        // A directory listed by its parent can be swapped for a link that leaves the root
        // before the walk descends into it; the entry-level check in the parent saw the
        // directory as it was when listed, so the descent decides against the location as it
        // is now. One resolve per directory, and only while a confinement scope is active.
        var confinedRoot = CurrentConfinedRoot;
        if (confinedRoot is not null && IsOutsideRootPhysically(directory.FullName, confinedRoot, confinedRoot))
        {
            report($"Skipping {directory.FullName}: the directory now resolves outside the confinement root.");
            yield break;
        }

        if (!visited.Add(ResolveDirectoryIdentity(directory)))
        {
            // A link back into a directory already being walked; its files are reported through
            // the path that reached them first.
            yield break;
        }

        List<FileInfo> fileEntries;
        List<DirectoryInfo> subdirectories;
        try
        {
            // Materialize inside the try: the lazy enumerators throw during iteration, and
            // `yield return` cannot live inside a try that has a catch clause. Sorted by name:
            // file systems list a directory in their own order (hash order on ext4 and APFS,
            // different from one machine to the next), and that order becomes the order of the
            // syntax trees, the analyzed assemblies and every first-wins choice made from them,
            // so the same tree has to be read in the same order everywhere.
            fileEntries = directory.EnumerateFiles(searchPattern, SearchOption.TopDirectoryOnly).OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
            subdirectories = directory.EnumerateDirectories().OrderBy(subdirectory => subdirectory.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathTooLongException or DirectoryNotFoundException)
        {
            CountReadFailure();
            report($"Skipping unreadable directory {directory.FullName}: {ex.Message}");
            yield break;
        }

        foreach (var file in fileEntries)
        {
            if (PathExclusions.IsExcluded(file.FullName, isDirectory: false))
            {
                DebugLog.NoteExcluded(isDirectory: false);
                continue;
            }
            if (LeavesConfinement(file))
            {
                report($"Skipping {file.FullName}: its link target resolves outside the confinement root.");
                continue;
            }
            yield return file.FullName;
        }
        foreach (var subdirectory in subdirectories)
        {
            // A directory named node_modules below the root is an npm package store, which no
            // tree reader reads as the tree's own (issue #153). It is pruned here, before the
            // visited set: a workspace link (node_modules/api -> ../packages/api) listed first
            // would otherwise mark the tree's own project visited and hide it, and every walk
            // would list a store of thousands of packages only for the readers to drop them
            // (issue #152). The root itself may be one.
            if (subdirectory.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // An excluded directory is pruned, not filtered: nothing beneath it is read.
            if (PathExclusions.IsExcluded(subdirectory.FullName, isDirectory: true))
            {
                DebugLog.NoteExcluded(isDirectory: true);
                continue;
            }
            if (LeavesConfinement(subdirectory))
            {
                report($"Skipping {subdirectory.FullName}: its link target resolves outside the confinement root.");
                continue;
            }
            foreach (var file in EnumerateDirectory(subdirectory, searchPattern, report, visited, depth + 1))
            {
                yield return file;
            }
        }
    }

    /// <summary>
    ///     Identity used for cycle detection: the final link target where the directory is a
    ///     link, otherwise its own full path. Resolution is best-effort - a broken or racing
    ///     link falls back to the path, which still terminates because the depth limit applies.
    /// </summary>
    private static string ResolveDirectoryIdentity(DirectoryInfo directory)
    {
        try
        {
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return directory.FullName;
        }
    }
}

/// <summary>
///     The read-only stream the confined open returns. On Unix the descriptor came from libc
///     <c>open</c> with <c>O_NONBLOCK</c>, which .NET reads as an asynchronous handle, and
///     <see cref="RandomAccess" /> then did not honor explicit offsets for it on macOS (a seek
///     back read the wrong bytes), so the stream drives the descriptor itself with
///     <c>lseek</c> and <c>read</c>. On Windows the handle is .NET's own from
///     <see cref="File.OpenHandle" />, so reads go through <see cref="RandomAccess" /> at the
///     stream's position. Every read fills across short reads and stops at the stat size.
/// </summary>
/// <remarks>
///     Reads are served through one internal buffer, refilled at the stream's position: a
///     <see cref="System.Reflection.PortableExecutable.PEReader" /> reads PE headers a field at
///     a time and seeks back between passes, and every small read was a system call of its own,
///     which on a built tree was most of the wall-clock regression of issue #147 (issue #150).
///     A seek inside the buffered range moves the position only; the descriptor is positioned
///     when the next refill or raw read needs it.
/// </remarks>
internal sealed class SafeFileStream(SafeFileHandle handle) : Stream
{
    private const int BufferSize = 4096;
    private readonly long _length = GetLengthOrRefuse(handle);
    private long _position;
    private bool _disposed;
    private byte[]? _buffer;
    private long _bufferStart;
    private int _bufferCount;

    public SafeFileHandle Handle => handle;

    /// <summary>
    ///     Disposing the stream closes the descriptor: the handle owns the open file, and
    ///     leaving it to the finalizer held one descriptor per read until a collection ran,
    ///     which on a tree of small files ran out of descriptors with only a stderr warning
    ///     saying so. Idempotent, because the confined open's error path disposes the handle
    ///     directly when construction fails.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            base.Dispose(disposing);
            return;
        }
        _disposed = true;
        if (disposing)
        {
            handle.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>The stat size, refusing the handle when it names a FIFO, a pipe or a socket: the scan reads regular tree files, and anything else named like one is not content.</summary>
    private static long GetLengthOrRefuse(SafeFileHandle handle)
    {
        try
        {
            return RandomAccess.GetLength(handle);
        }
        catch (NotSupportedException ex)
        {
            throw new IOException("not a regular file", ex);
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBuffer(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length && _position < _length)
        {
            // A request at least as large as the buffer reads straight from the descriptor:
            // buffering it first would copy through a 4 KiB window and pay one system call per
            // window for the multi-megabyte metadata reads (review of issue #150). The buffered
            // range is gone either way, because the descriptor moved past it.
            if (buffer.Length - total >= BufferSize)
            {
                _bufferCount = 0;
                var read = ReadAtPosition(buffer[total..]);
                if (read <= 0)
                {
                    break;
                }

                _position += read;
                total += read;
                continue;
            }

            if (!EnsureBuffered())
            {
                break;
            }

            // A read() can return fewer bytes than asked (a signal landing mid-transfer
            // does that without EINTR, and busy parallel runs make it observable); callers
            // like ZipArchive's end-of-file scan rely on full reads, so the buffer serves
            // what it holds and the loop keeps filling before returning.
            var available = (int)Math.Min((long)buffer.Length - total, _bufferStart + _bufferCount - _position);
            _buffer!.AsSpan((int)(_position - _bufferStart), available).CopyTo(buffer[total..]);
            _position += available;
            total += available;
        }
        return total;
    }

    public override async System.Threading.Tasks.Task<int> ReadAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
    {
        ValidateBuffer(buffer, offset, count);
        if (count == 0 || _position >= _length)
        {
            return 0;
        }
        return await System.Threading.Tasks.Task.Run(() => Read(buffer, offset, count), cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset,
        };
        if (target < 0)
        {
            throw new IOException("seek before the start of the file");
        }

        // Inside the buffered range the descriptor needs no positioning; the next refill
        // positions it when the read leaves the range.
        _position = target;
        return _position;
    }

    /// <summary>
    ///     Whether the stream's position is covered by the buffer, refilling it there when it
    ///     is not. The refill reads the descriptor at the position, which positions it (an
    ///     explicit offset on Windows, an <c>lseek</c> before the read on Unix), so a seek that
    ///     only moved the stream's position is safe.
    /// </summary>
    private bool EnsureBuffered()
    {
        if (_position >= _bufferStart && _position < _bufferStart + _bufferCount)
        {
            return true;
        }

        var remaining = _length - _position;
        if (remaining <= 0)
        {
            return false;
        }

        _buffer ??= new byte[BufferSize];
        _bufferStart = _position;
        _bufferCount = ReadAtPosition(_buffer.AsSpan(0, (int)Math.Min(BufferSize, remaining)));
        return _bufferCount > 0;
    }

    /// <summary>One descriptor read at the stream's position, capped at the stat size.</summary>
    private int ReadAtPosition(Span<byte> buffer)
    {
        var remaining = _length - _position;
        if (remaining < buffer.Length)
        {
            buffer = buffer[..(int)remaining];
        }
        if (OperatingSystem.IsWindows())
        {
            return RandomAccess.Read(handle, buffer, _position);
        }

        // The descriptor's own position is whatever the last refill or raw read left it at, so
        // every descriptor read positions first; inside one buffered refill that is one lseek
        // per 4 KiB instead of one per field.
        SafeFileRead.Native.SeekDescriptor(handle, _position);
        return SafeFileRead.Native.ReadFromDescriptor(handle, buffer);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private static void ValidateBuffer(byte[] buffer, int offset, int count)
    {
        if (offset < 0 || count < 0 || buffer.Length - offset < count)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
    }
}

