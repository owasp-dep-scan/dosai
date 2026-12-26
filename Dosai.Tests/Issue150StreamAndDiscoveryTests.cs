using Depscan;
using Depscan.Infrastructure;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #150: the confined open's stream had no buffer, so a PEReader reading PE headers a
///     field at a time paid one system call per field, and discovery resolved every candidate
///     assembly's whole path from the file system root once per discovery pass. The stream now
///     serves reads through one internal buffer (with the descriptor positioned when a refill
///     needs it), and the discovery filters remember their outside-root answers per command.
/// </summary>
public class Issue150StreamAndDiscoveryTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue150-" + Guid.NewGuid().ToString("N"));

    public Issue150StreamAndDiscoveryTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void SafeFileStream_BufferedReads_MatchTheFileBytesAcrossSeeksAndRefills()
    {
        var path = System.IO.Path.Combine(_root, "sample.bin");
        // Three buffer refills and a half: every chunk boundary and every seek-back crosses
        // the internal 4096-byte buffer.
        var expected = new byte[10_000 + 137];
        new Random(150).NextBytes(expected);
        File.WriteAllBytes(path, expected);

        using var stream = SafeFileRead.OpenRead(path);
        Assert.Equal(expected.Length, stream.Length);

        var actual = new byte[expected.Length];
        var total = 0;
        var chunk = new byte[256];
        while (total < actual.Length)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0)
            {
                break;
            }

            chunk.AsSpan(0, read).CopyTo(actual.AsSpan(total));
            total += read;
        }

        Assert.Equal(expected, actual);

        // A seek back into buffered range reads the same bytes again.
        stream.Seek(0, SeekOrigin.Begin);
        var head = new byte[100];
        Assert.Equal(head.Length, stream.Read(head, 0, head.Length));
        Assert.Equal(expected[..100], head);

        // Seek to the end reports zero bytes, then a seek to a refill boundary reads cleanly.
        stream.Seek(0, SeekOrigin.End);
        Assert.Equal(0, stream.Read(head, 0, head.Length));
        stream.Seek(4096, SeekOrigin.Begin);
        var middle = new byte[4096];
        Assert.Equal(middle.Length, stream.Read(middle, 0, middle.Length));
        Assert.Equal(expected[4096..8192], middle);

        // The Span overload reads the same stream correctly.
        stream.Seek(0, SeekOrigin.Begin);
        var spanBuffer = new byte[expected.Length];
        var spanTotal = 0;
        while (spanTotal < spanBuffer.Length)
        {
            var read = stream.Read(spanBuffer.AsSpan(spanTotal, Math.Min(1000, spanBuffer.Length - spanTotal)));
            if (read <= 0)
            {
                break;
            }

            spanTotal += read;
        }

        Assert.Equal(expected, spanBuffer);
    }

    [Fact]
    public void OutsideRootMemo_MatchesIsOutsideRootPhysically()
    {
        var insidePath = System.IO.Path.Combine(_root, "Inside.dll");
        File.WriteAllText(insidePath, string.Empty);

        var memo = new SafeFileRead.OutsideRootMemo(_root);

        Assert.False(memo.IsOutside(insidePath));
        Assert.False(SafeFileRead.IsOutsideRootPhysically(insidePath, _root));
        // Remembered answers stay consistent with the direct check.
        Assert.False(memo.IsOutside(insidePath));

        // A path that does not resolve counts as inside, both ways.
        var missing = System.IO.Path.Combine(_root, "Missing.dll");
        Assert.False(memo.IsOutside(missing));
        Assert.False(SafeFileRead.IsOutsideRootPhysically(missing, _root));

        // A link out of the root reads as outside on hosts that allow creating and resolving
        // links; some Windows temp directories deny one or the other, where an unresolvable
        // path counts as inside, and the memo must agree with the direct check there too.
        using var outside = new OutsideDir();
        var linkedPath = System.IO.Path.Combine(_root, "Linked.dll");
        try
        {
            File.CreateSymbolicLink(linkedPath, outside.Path);
            _ = File.ResolveLinkTarget(linkedPath, returnFinalTarget: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            return;
        }

        Assert.True(memo.IsOutside(linkedPath));
        Assert.True(SafeFileRead.IsOutsideRootPhysically(linkedPath, _root));
    }

    private sealed class OutsideDir : IDisposable
    {
        public OutsideDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue150-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "outside.dll"), string.Empty);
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
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
