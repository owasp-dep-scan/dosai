using System.Diagnostics;
using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Tests that assert a wall-clock bound run in this collection, alone and after the
///     parallel ones: under the full suite's parallel load a scan that takes seconds on its own
///     can take several times as long, and the bound would then fail for the wrong reason.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WallClockCollection
{
    public const string Name = "Wall-clock bounds";
}

[Collection(WallClockCollection.Name)]
public class ChainLinearTimeTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-chain-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void ChainOfEmptyCalls_OnOneDeclarationLine_ScansLinearly()
    {
        // "public ()()()...": every call's callee is the chain before it, so any per-call use of
        // the callee's Span, rendered text or bound operation is quadratic in the chain. 200 KB
        // took about 30 seconds in a Release build of dataflows that way (the regex-literal scan
        // bound every call), and about 3 now; the bound leaves room for a Debug build on a busy runner.
        using var root = new TempDir();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root.Path, "Hostile.cs"), "public " + string.Concat(Enumerable.Repeat("()", 100_000)) + "x\n");

        var watch = Stopwatch.StartNew();
        DataFlowAnalyzer.Analyze(root.Path);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"dataflows took {watch.Elapsed.TotalSeconds:F1}s on a chain of empty calls");
    }
}
