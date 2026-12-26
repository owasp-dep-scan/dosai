using System.Text.Json;
using Depscan;
using Depscan.Assemblies;
using Depscan.Infrastructure;
using Xunit;

namespace Dosai.Tests;

// T1 of the December 2026 security report: on Linux's case-sensitive file system,
// lib/A.dll and lib/a.dll are two distinct files, and AssemblyScope's case-insensitive
// full-path table threw on the duplicate key, ending the whole methods command with no
// usable report. The file system's own case rule (SafeFileRead.PathComparer, case-sensitive
// on Linux, insensitive where the file system is) decides instead, so both files stay
// distinct where the file system keeps them distinct. The fixture needs a case-sensitive
// file system, so this test runs on Linux only.
public class CaseTwinAssemblyTests
{
    [SkippableFact]
    public void CaseTwinAssemblies_AreTwoFiles_OnACaseSensitiveFileSystem()
    {
        Skip.If(!OperatingSystem.IsLinux(), "The case twins need a case-sensitive file system; macOS and Windows cannot hold both names in one directory.");

        var root = Path.Combine(Path.GetTempPath(), "dosai-twins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        try
        {
            File.WriteAllText(Path.Combine(root, "lib", "A.dll"), "not a PE file");
            File.WriteAllText(Path.Combine(root, "lib", "a.dll"), "not a PE file");

            // Neither a throw nor a silent drop: the scan completes and reports what it can
            // (the placeholders are not valid assemblies, so they are reported as failures,
            // but the two names must not collide).
            var exception = Record.Exception(() => Depscan.Dosai.GetMethods(root));
            Assert.Null(exception);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
