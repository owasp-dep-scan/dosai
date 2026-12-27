using Depscan;
using Depscan.DataFlow;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

// The IL pass follows a state per path and joins the paths whose states compare equal, within a
// budget of states for each method. Two states compare equal when nothing tells them apart, and
// not when one of them holds a taint the other lacks.
[Collection(Depscan.Tests.WallClockCollection.Name)]
public sealed class IlStateSignatureTests
{
    // Every branch may or may not assign its own local a clean value: 2^18 combinations that all
    // read the same.
    private static readonly string Branches = string.Concat(Enumerable.Range(0, 18).Select(index =>
        $"string v{index}; if (Flag({index})) {{ v{index} = Clean(); Use(v{index}); }}\n"));

    // Every branch may or may not add the same value to the list once more.
    private static readonly string Additions = string.Concat(Enumerable.Range(0, 18).Select(index =>
        $"if (Flag({index})) {{ parts.Add(t!); }}\n"));

    private static readonly string Source = $$"""
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Text.RegularExpressions;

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

            static void ManyAdditionsOfOneTaint()
            {
                var t = Console.ReadLine();
                var parts = new List<string>();
                {{Additions}}
                Process.Start(parts[0]);
            }

            static void TaintedArgumentOnTheLastPath()
            {
                var t = Console.ReadLine();
                Process.Start(Flag(1) ? "ls" : Flag(2) ? Clean() : Flag(3) ? Clean() : t!);
            }

            // The list holds the same nodes on every path, and on all but the last only as an escaped value.
            static void UnescapedOnTheLastPath()
            {
                var t = Console.ReadLine()!;
                var escaped = Regex.Escape(t);
                var parts = new List<string>();
                if (Flag(1)) { parts.Add(escaped); }
                else if (Flag(2)) { Pause(); parts.Add(escaped); }
                else if (Flag(3)) { Pause(); Pause(); parts.Add(escaped); }
                else { Pause(); Pause(); Pause(); parts.Add(t); parts.Add(escaped); }
                Pause();
                _ = new Regex(parts[0]);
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
        string[] expected =
        [
            "CleanWriteOnTheLongPath", "CleanWriteOnTheShortPath", "ManyAdditionsOfOneTaint", "ManyCleanLocals",
            "TaintedArgumentOnTheLastPath", "TaintedFieldOnTheLastPath", "TaintedMemberOnTheLastPath",
            "UnescapedOnTheLastPath"
        ];
        var methods = result.Slices.Select(slice => nodes[slice.SinkId].MethodName).Distinct();
        Assert.Equal(expected, methods.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_Build_KeepsPathsWithDifferentTaintsApart()
    {
        using var tree = new TempTree("il-state-different-taints");
        var dll = EmitFixture.Emit(tree.Root, "App", """
            using System;
            using System.Diagnostics;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    var typed = Console.ReadLine()!;
                    string command;
                    if (args.Length == 1) { command = typed; }
                    else if (args.Length == 2) { Pause(); command = typed; }
                    else if (args.Length == 3) { Pause(); Pause(); command = typed; }
                    else { Pause(); Pause(); Pause(); Pause(); command = args[0]; }
                    Pause();
                    Process.Start(command);
                }

                static void Pause() { }
            }
            """, "Program.cs");

        var result = DataFlowAnalyzer.Analyze(dll);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var sources = result.Slices.Select(slice => nodes[slice.SourceId].Name).Distinct();
        Assert.Equal(["ReadLine", "args"], sources.Order(StringComparer.Ordinal));
    }

    // Many locals hold a value that has passed many calls, and many instructions follow. Comparing
    // the states of those instructions must not cost more for each call the value has passed.
    [Fact]
    public void DataFlows_Build_FollowsAValueThatHasPassedManyCallsInSeconds()
    {
        var calls = string.Concat(Enumerable.Repeat("value = value.Trim();\n", 200));
        var copies = string.Concat(Enumerable.Range(0, 300).Select(index => $"var copy{index} = value;\n"));
        var pauses = string.Concat(Enumerable.Repeat("Pause();\n", 3000));
        using var tree = new TempTree("il-state-many-calls");
        var dll = EmitFixture.Emit(tree.Root, "App", $$"""
            using System;
            using System.Diagnostics;

            public static class Program
            {
                public static void Main()
                {
                    var value = Console.ReadLine()!;
                    {{calls}}
                    {{copies}}
                    {{pauses}}
                    Process.Start(copy0);
                }

                static void Pause() { }
            }
            """, "Program.cs");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = DataFlowAnalyzer.Analyze(dll);
        watch.Stop();

        Assert.Single(result.Slices);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"the analysis took {watch.Elapsed.TotalSeconds:F1} s");
    }
}
