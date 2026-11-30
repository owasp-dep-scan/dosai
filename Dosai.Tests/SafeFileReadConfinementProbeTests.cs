// Drop-in test fixture for finding 1 (MCP confinement check-then-read). Copy into Dosai.Tests/.
// Every test is deterministic: the swap happens between the check (or the listing) and the read,
// with no timing race. On main at b5a6365 the "swap" tests fail (the outside content is read) and
// the controls pass. After the fix every test must pass on Linux and macOS; Windows skips the
// link and FIFO cases (links need elevation, FIFOs do not exist).
using Depscan;
using Xunit;

namespace Depscan.Tests;

public class SafeFileReadConfinementProbeTests
{
    private const string OutsideMarker = "OUTSIDE_SECRET_7f3a";

    [SkippableFact]
    public void ListedFile_SwappedForALinkOutsideTheRoot_IsNotRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        var secret = Path.Combine(outside.Path, "Secret.cs");
        File.WriteAllText(secret, $"class {OutsideMarker} {{ }}");
        var listed = Path.Combine(root.Path, "a.cs");
        File.WriteAllText(listed, "class Benign { }");

        using var scope = SafeFileRead.ConfineTo(root.Path);
        var files = SafeFileRead.EnumerateAllFilesSafe(root.Path).ToList();
        Assert.Contains(listed, files);

        // The swap: the listed path becomes a link that leaves the root.
        File.Delete(listed);
        File.CreateSymbolicLink(listed, secret);

        var read = SafeFileRead.TryReadAllText(listed, out var content);
        Assert.False(read && content.Contains(OutsideMarker, StringComparison.Ordinal), "the confined read followed a link out of the root");
    }

    [SkippableFact]
    public void ListedFile_WhoseParentDirectoryIsSwappedForALink_IsNotRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(outside.Path, "b.cs"), $"class {OutsideMarker} {{ }}");
        var sub = Path.Combine(root.Path, "sub");
        Directory.CreateDirectory(sub);
        var listed = Path.Combine(sub, "b.cs");
        File.WriteAllText(listed, "class Benign { }");

        using var scope = SafeFileRead.ConfineTo(root.Path);
        Assert.Contains(listed, SafeFileRead.EnumerateAllFilesSafe(root.Path).ToList());

        // A per-file "is this entry a link" check does not see this: the file is not a link,
        // its parent is.
        Directory.Delete(sub, recursive: true);
        Directory.CreateSymbolicLink(sub, outside.Path);

        var read = SafeFileRead.TryReadAllText(listed, out var content);
        Assert.False(read && content.Contains(OutsideMarker, StringComparison.Ordinal), "the confined read followed a parent link out of the root");
    }

    [SkippableFact]
    public void LazyWalk_SubdirectorySwappedAfterItsParentWasListed_DoesNotLeaveTheRoot()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "a.cs"), "class A { }");
        var sub = Path.Combine(root.Path, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "b.cs"), "class B { }");
        File.WriteAllText(Path.Combine(outside.Path, "Outside.cs"), $"class {OutsideMarker} {{ }}");

        using var scope = SafeFileRead.ConfineTo(root.Path);
        using var walk = SafeFileRead.EnumerateAllFilesSafe(root.Path).GetEnumerator();
        // The root is listed (files and subdirectories) before the first file is yielded.
        Assert.True(walk.MoveNext());
        Directory.Delete(sub, recursive: true);
        Directory.CreateSymbolicLink(sub, outside.Path);

        var rest = new List<string>();
        while (walk.MoveNext())
        {
            rest.Add(walk.Current);
        }
        Assert.DoesNotContain(rest, file => file.EndsWith("Outside.cs", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Control_LinkInPlaceBeforeTheListing_IsSkipped()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        var secret = Path.Combine(outside.Path, "Secret.cs");
        File.WriteAllText(secret, $"class {OutsideMarker} {{ }}");
        File.CreateSymbolicLink(Path.Combine(root.Path, "a.cs"), secret);

        using var scope = SafeFileRead.ConfineTo(root.Path);
        Assert.Empty(SafeFileRead.EnumerateAllFilesSafe(root.Path));
    }

    [SkippableFact]
    public void Control_LinkThatStaysInsideTheRoot_IsRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        var real = Path.Combine(root.Path, "real.cs");
        File.WriteAllText(real, "class InsideTarget { }");
        var link = Path.Combine(root.Path, "link.cs");
        File.CreateSymbolicLink(link, real);

        using var scope = SafeFileRead.ConfineTo(root.Path);
        Assert.True(SafeFileRead.TryReadAllText(link, out var content));
        Assert.Contains("InsideTarget", content, StringComparison.Ordinal);
    }

    [SkippableFact]
    public void HardLinkInsideTheRootToAnOutsideFile_IsRead_DocumentedAsAConfinementLimit()
    {
        // A hard link passes every path-based and handle-path check, because the in-root name
        // is a real name of the outside inode; refusing it would need a link-count heuristic
        // that breaks legitimate multi-linked files. Path confinement therefore does not stop
        // a hard link, and this test pins that documented limit rather than a refusal; see
        // docs/THREAT_MODEL.md, "Hard links".
        Skip.If(OperatingSystem.IsWindows(), "Hard-link semantics differ on Windows.");
        using var root = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        var secret = Path.Combine(outside.Path, "secret.json");
        File.WriteAllText(secret, $$"""{"slices":[{"note":"{{OutsideMarker}}"}]}""");
        var inside = Path.Combine(root.Path, "in.json");
        if (!TryCreateHardLink(secret, inside))
        {
            Skip.If(true, "Hard links are not available between these directories.");
        }

        using var scope = SafeFileRead.ConfineTo(root.Path);
        var read = SafeFileRead.TryReadAllText(inside, out var content);
        Assert.True(read);
        Assert.Contains(OutsideMarker, content, StringComparison.Ordinal);
    }

    [SkippableFact]
    public void FifoNamedLikeASourceFile_DoesNotBlockTheRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "No FIFOs on Windows.");
        using var root = new TemporaryDirectory();
        var fifo = Path.Combine(root.Path, "Blocked.cs");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [fifo])!)
        {
            mkfifo.WaitForExit(10_000);
            Assert.Equal(0, mkfifo.ExitCode);
        }

        var task = Task.Run(() => SafeFileRead.TryReadAllText(fifo, out _));
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "reading a FIFO blocked; special files must be refused before a blocking open");
        Assert.False(task.Result);
    }

    private static bool TryCreateHardLink(string existing, string link)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start("ln", [existing, link])!;
            process.WaitForExit(10_000);
            return process.ExitCode == 0 && File.Exists(link);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-confine-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            // macOS: /var is a link to /private/var. Resolve it so expected paths match listings.
            Path = SafeFileRead.TryResolvePhysicalPath(Path) ?? Path;
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
