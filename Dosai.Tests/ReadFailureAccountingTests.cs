using System.Text.Json;
using Depscan.Infrastructure;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, finding 2: SafeFileStream never disposed its descriptor.
// Stream's Dispose(bool) did nothing with the SafeFileHandle field, so every tree read held
// its descriptor until a finalizer ran; a tree of small files allocated little and ran few
// collections, reached the process descriptor limit, and came back a truncated report at
// exit 0 with the losses only on stderr. The tests pin the closed descriptor, the unlocked
// directory, and the read failures reaching Diagnostics.
public class ReadFailureAccountingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [SkippableFact]
    public void Dispose_ClosesTheDescriptorWithoutWaitingForAFinalizer()
    {
        Skip.If(OperatingSystem.IsWindows(), "Descriptor accounting here is the Unix /proc/self/fd and /dev/fd listing.");

        var directory = Path.Combine(Path.GetTempPath(), "dosai-fd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            const int files = 100;
            for (var index = 0; index < files; index++)
            {
                File.WriteAllText(Path.Combine(directory, $"F{index}.txt"), new string('a', 64));
            }

            var before = OpenDescriptorCount();
            for (var index = 0; index < files; index++)
            {
                using var stream = SafeFileRead.OpenRead(Path.Combine(directory, $"F{index}.txt"));
                // No read, no allocation: a collection here would release the leaked
                // descriptors early and blur the answer.
            }
            var after = OpenDescriptorCount();

            Assert.True(after - before < 10, $"Disposing {files} streams left {after - before} descriptors open (before {before}, after {after}); a leaked handle waits for a finalizer.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Scan_ThenDeletingTheTreeAtOnce_Succeeds()
    {
        // Windows: a leaked handle locks the file against deletion for the process lifetime.
        var directory = Path.Combine(Path.GetTempPath(), "dosai-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "App.cs"), "class App { void M() { System.Console.WriteLine(1); } }\n");
        File.WriteAllText(Path.Combine(directory, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(directory), JsonOptions)!;
        Assert.NotEmpty(slice.Methods!);

        Directory.Delete(directory, recursive: true);
        Assert.False(Directory.Exists(directory), "The scanned directory could not be deleted at once; a handle is still open on it.");
    }

    [SkippableFact]
    public void ReadFailures_CountedIntoDiagnostics()
    {
        Skip.If(OperatingSystem.IsWindows(), "The FIFO fixture needs Unix special files.");

        var directory = Path.Combine(Path.GetTempPath(), "dosai-readfail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "Good.cs"), "class Good { void M() { System.Console.WriteLine(1); } }\n");
            // A FIFO named like a source file: the confined open refuses it as not a regular
            // file, a read failure the report must account for instead of only warning on
            // stderr.
            var fifo = Path.Combine(directory, "Bad.cs");
            var mkfifo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/mkfifo", QuoteForShell(fifo))
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(mkfifo);
            mkfifo.WaitForExit();
            Assert.True(File.Exists(fifo), "mkfifo failed to create the fixture.");

            var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(directory), JsonOptions)!;
            Assert.Contains(slice.Diagnostics!, line => line.Contains("tree file read(s) failed", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [SkippableFact]
    public void ReadFailures_OfTwoScansInParallel_AreEachCommandsOwn()
    {
        Skip.If(OperatingSystem.IsWindows(), "The FIFO fixture needs Unix special files.");

        // Per-root caches remember what a first scan read, so every measurement scans a tree
        // of its own.
        var trees = new List<string>();
        string Tree(int fifos)
        {
            var tree = CreateTreeWithFifos(fifos);
            trees.Add(tree);
            return tree;
        }
        try
        {
            var aloneFew = MethodsFailureCount(Tree(1));
            var aloneMany = MethodsFailureCount(Tree(3));
            Assert.True(aloneFew > 0 && aloneMany > aloneFew, $"the fixtures must differ (got {aloneFew} and {aloneMany})");

            for (var round = 0; round < 3; round++)
            {
                var few = Tree(1);
                var many = Tree(3);
                using var barrier = new Barrier(2);
                var first = Task.Run(() => { barrier.SignalAndWait(); return MethodsFailureCount(few); });
                var second = Task.Run(() => { barrier.SignalAndWait(); return MethodsFailureCount(many); });
                Assert.Equal(aloneFew, first.Result);
                Assert.Equal(aloneMany, second.Result);
            }
        }
        finally
        {
            foreach (var tree in trees)
            {
                Directory.Delete(tree, recursive: true);
            }
        }
    }

    [SkippableFact]
    public void ReadFailures_OfACryptoRunWithDataFlows_CoverTheWholeRun()
    {
        Skip.If(OperatingSystem.IsWindows(), "The FIFO fixture needs Unix special files.");

        var tree = CreateTreeWithFifos(2);
        try
        {
            var dataFlowAlone = Depscan.DataFlow.DataFlowAnalyzer.Analyze(tree).Diagnostics.Select(FailureCount).Max();
            var crypto = Depscan.Crypto.CryptoAnalyzer.Analyze(tree);

            // The data-flow pass inside the crypto run used to consume the count the crypto
            // report prints at its end, so the crypto report named only what was read after it.
            Assert.True(crypto.Diagnostics.Select(FailureCount).Max() >= dataFlowAlone,
                "the crypto report must include the failures of the data-flow pass it ran");
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    private static int MethodsFailureCount(string tree)
    {
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree), JsonOptions)!;
        return slice.Diagnostics!.Select(FailureCount).Max();
    }

    private static int FailureCount(string diagnostic)
    {
        var match = System.Text.RegularExpressions.Regex.Match(diagnostic, @"^(\d+) tree file read\(s\) failed", System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    private static string CreateTreeWithFifos(int fifos)
    {
        var directory = Path.Combine(Path.GetTempPath(), "dosai-readfail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "Good.cs"), "class Good { void M() { System.Console.WriteLine(System.Console.ReadLine()); System.Security.Cryptography.MD5.Create(); } }\n");
        for (var index = 0; index < fifos; index++)
        {
            var fifo = Path.Combine(directory, $"Bad{index}.cs");
            using var mkfifo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/mkfifo", QuoteForShell(fifo))
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(mkfifo);
            mkfifo.WaitForExit();
            Assert.True(File.Exists(fifo), "mkfifo failed to create the fixture.");
        }
        return directory;
    }

    private static int OpenDescriptorCount()
    {
        if (OperatingSystem.IsLinux())
        {
            return Directory.GetFiles("/proc/self/fd").Length;
        }
        return Directory.GetFiles("/dev/fd").Length;
    }

    private static string QuoteForShell(string path) => "\"" + path.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
