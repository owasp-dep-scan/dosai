using Depscan.DataFlow;
using Depscan.Tests;
using Xunit;

namespace Dosai.Tests;

// What the jumps of a method cost in memory. The test reads how much the process allocates, so it runs alone.
[Collection(WallClockCollection.Name)]
public sealed class JumpMemoryTests
{
    // Each label is jumped to twice, once from a branch that sets a variable of its own and cleans it again. No label
    // changes what the method holds, so what a scan allocates for a label does not depend on how many others there are.
    private static string Labels(int count) => $$"""
        using System;
        using System.Diagnostics;
        static class Program
        {
            static void Main()
            {
                var n = DateTime.Now.Year;
                {{Lines(count, at => $"var a{at} = \"ls\";")}}
                {{Lines(count, at => $"if (n == {at}) {{ a{at} = Console.ReadLine(); a{at} = \"ls\"; goto l{at}; }}")}}
                {{Lines(count, at => $"if (n == -{at}) goto l{at};")}}
                {{Lines(count, at => $"l{at}: n++;")}}
                Process.Start(a0);
            }
        }
        """;

    private static string Lines(int count, Func<int, string> line) =>
        string.Join("\n", Enumerable.Range(0, count).Select(line));

    private static long AllocatedByAScanOf(int labels)
    {
        using var tree = new TempTree("jump-memory");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), Labels(labels));
        var before = GC.GetTotalAllocatedBytes(precise: true);
        DataFlowAnalyzer.Analyze(tree.Root);
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    [Fact]
    public void DataFlows_FourTimesTheLabels_AllocatesAboutAsMuchForEachLabel()
    {
        // The first scan of a process also loads what every later one finds loaded.
        AllocatedByAScanOf(1);
        var withOne = AllocatedByAScanOf(1);
        var forEachOfFew = (AllocatedByAScanOf(400) - withOne) / 400.0;
        var forEachOfMany = (AllocatedByAScanOf(1_600) - withOne) / 1_600.0;

        Assert.InRange(forEachOfMany, 0, 2 * forEachOfFew);
    }
}
