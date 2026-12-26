using System.Runtime.InteropServices;
using Depscan.Infrastructure;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, hardening note: the Linux open-flags constant written as
// O_NOCTTY read 0x0400, which is O_APPEND; O_NOCTTY is octal 0400, hex 0x100. The flags'
// outcomes are pinned here on the running platform: a directory opens through O_DIRECTORY, a
// symlinked component fails the O_NOFOLLOW walk with ELOOP, and a plain file inside the root
// opens (the FIFO refusal pinned elsewhere covers O_NONBLOCK). O_DIRECTORY and O_NOFOLLOW
// are architecture-dependent on Linux: arm and arm64 keep the AArch32 numbering (0x4000 and
// 0x8000, per the kernel's arch/arm64 uapi fcntl.h) where the asm-generic architectures use
// 0x10000 and 0x20000, and the constant selection runs on the process architecture.
public class UnixOpenFlagsTests
{
    [SkippableFact]
    public void OpenDirectoryDescriptor_OpensADirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "The flags are the Unix open(2) constants.");
        using var root = new TemporaryDirectory();

        var descriptor = SafeFileRead.Native.OpenDirectoryDescriptor(root.Path);
        try
        {
            Assert.True(descriptor >= 0, $"open(dir, O_DIRECTORY|...) failed with errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
        }
        finally
        {
            if (descriptor >= 0)
            {
                Close(descriptor);
            }
        }
    }

    [SkippableFact]
    public void WalkedOpen_SymlinkedComponent_FailsWithEloop()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "Real.txt"), "content");
        Directory.CreateSymbolicLink(Path.Combine(root.Path, "Link"), "Real.txt");

        var directoryDescriptor = SafeFileRead.Native.OpenDirectoryDescriptor(root.Path);
        Assert.True(directoryDescriptor >= 0, "the walked open could not open its root directory");
        try
        {
            var descriptor = SafeFileRead.Native.OpenAt(directoryDescriptor, "Link", SafeFileRead.Native.OpenWalkedFlags);
            if (descriptor >= 0)
            {
                Close(descriptor);
            }
            Assert.True(descriptor < 0, "the O_NOFOLLOW walk opened a symlink instead of failing");
            Assert.Equal(SafeFileRead.Native.SymlinkLoop, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        }
        finally
        {
            Close(directoryDescriptor);
        }
    }

    [SkippableFact]
    public void WalkedOpen_PlainFileInsideTheRoot_Succeeds()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "Real.txt"), "content");

        var directoryDescriptor = SafeFileRead.Native.OpenDirectoryDescriptor(root.Path);
        Assert.True(directoryDescriptor >= 0, "the walked open could not open its root directory");
        try
        {
            var descriptor = SafeFileRead.Native.OpenAt(directoryDescriptor, "Real.txt", SafeFileRead.Native.OpenWalkedFlags);
            try
            {
                Assert.True(descriptor >= 0, $"openat(dir, file, O_NOFOLLOW|...) failed with errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
            }
            finally
            {
                if (descriptor >= 0)
                {
                    Close(descriptor);
                }
            }
        }
        finally
        {
            Close(directoryDescriptor);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int descriptor);

    private static void Close(int descriptor)
    {
        if (close(descriptor) != 0)
        {
            Assert.Fail($"close({descriptor}) failed with errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-flags-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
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
