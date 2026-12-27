using Depscan;
using Depscan.DataFlow;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

// The IL pass follows a state per path and joins the paths whose states compare equal, within a
// budget of states for each method. Two states compare equal when nothing tells them apart, and
// not when one of them holds a taint the other lacks.
public sealed class IlStateSignatureTests
{
    // Every branch may or may not assign its own local a clean value: 2^18 combinations that all
    // read the same.
    private static readonly string Branches = string.Concat(Enumerable.Range(0, 18).Select(index =>
        $"string v{index}; if (Flag({index})) {{ v{index} = Clean(); Use(v{index}); }}\n"));

    private static readonly string Source = $$"""
        using System;
        using System.Diagnostics;

        public static class Program
        {
            private static string _command = "ls";
            private static string _stored = "ls";

            public static void Main() { }
            static bool Flag(int n) => Environment.ProcessorCount > n;
            static string Clean() => "a";
            static void Use(string s) { }
            static void Pause() { }

            static void ManyCleanLocals()
            {
                var t = Console.ReadLine();
                {{Branches}}
                Process.Start(t!);
            }

            static void TaintedFieldOnTheLastPath()
            {
                var t = Console.ReadLine();
                _command = "ls";
                if (Flag(1)) { } else if (Flag(2)) { Pause(); } else if (Flag(3)) { Pause(); Pause(); } else { Pause(); Pause(); Pause(); Pause(); _command = t!; Pause(); }
                Pause();
                Process.Start(_command);
            }

            private sealed class Job
            {
                public string Command = "ls";
            }

            static void TaintedMemberOnTheLastPath()
            {
                var t = Console.ReadLine();
                var job = new Job();
                if (Flag(1)) { } else if (Flag(2)) { Pause(); } else if (Flag(3)) { Pause(); Pause(); } else { Pause(); Pause(); Pause(); Pause(); job.Command = t!; Pause(); }
                Pause();
                Process.Start(job.Command);
            }

            static void Store() => _stored = Console.ReadLine()!;

            // The path that writes nothing reads what Store left in the field.
            static void CleanWriteOnTheShortPath()
            {
                if (Flag(1)) { _stored = "ls"; } else { Pause(); Pause(); Pause(); Pause(); }
                Pause();
                Process.Start(_stored);
            }

            static void CleanWriteOnTheLongPath()
            {
                if (Flag(1)) { Pause(); } else { Pause(); Pause(); Pause(); Pause(); _stored = "ls"; }
                Pause();
                Process.Start(_stored);
            }
        }
        """;

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_Build_JoinsOnlyThePathsThatReadTheSame(OptimizationLevel optimization)
    {
        using var tree = new TempTree("il-state-signature");
        var dll = Path.Combine(tree.Root, "App.dll");
        _ = optimization == OptimizationLevel.Release
            ? EmitFixture.EmitApplication(dll, "App", ("Program.cs", Source))
            : EmitFixture.Emit(tree.Root, "App", Source, "Program.cs");

        var result = DataFlowAnalyzer.Analyze(dll);

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("state budget", StringComparison.Ordinal));
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Equal(["CleanWriteOnTheLongPath", "CleanWriteOnTheShortPath", "ManyCleanLocals", "TaintedFieldOnTheLastPath", "TaintedMemberOnTheLastPath"], result.Slices.Select(slice => nodes[slice.SinkId].MethodName).Distinct().Order(StringComparer.Ordinal));
    }
}
