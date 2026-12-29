using Depscan;
using Depscan.DataFlow;
using Depscan.Reports;
using Xunit;

namespace Dosai.Tests;

// The edges of a data-flow report grow with the code and not with the square of it, and what a flow says
// stays the same: an edge leads to a step only from the steps the value can have passed last.
public sealed class DataFlowEdgeGrowthTests
{
    private const string Usings = "using System;\nusing System.Diagnostics;\n";

    private static string Steps(int count) => Usings + $$"""
        static class Program
        {
            static void Main()
            {
                var t0 = Console.ReadLine();
                {{string.Join("\n", Enumerable.Range(1, count).Select(step => $"var t{step} = t{step - 1}.Trim();"))}}
                Process.Start(t{{count}});
            }
        }
        """;

    private static string StoresAndReaders(int count) => Usings + $$"""
        static class Program
        {
            static string shared;
            {{string.Join("\n", Enumerable.Range(0, count).Select(number => $$"""
                static void Store{{number}}() { shared = Console.ReadLine().Trim(); }
                static void Use{{number}}() { var text = shared.Trim(); Process.Start(text); }
                """))}}
            static void Main() { }
        }
        """;

    private static string Handlers(int count) => Usings + $$"""
        static class Program
        {
            static void Main()
            {
                var t0 = Console.ReadLine();
                {{string.Join("\n", Enumerable.Range(1, 30).Select(step => $"var t{step} = t{step - 1}.Trim();"))}}
                {{string.Concat(Enumerable.Repeat("""
                    try { throw new Exception(t30); } catch (Exception e) { Process.Start(e.Message); }

                    """, count))}}
            }
        }
        """;

    private static DataFlowResult Analyze(string source, bool isBuilt)
    {
        using var tree = new TempTree("edge-growth");
        var path = isBuilt ? EmitFixture.Emit(tree.Root, "App", source, "Program.cs") : tree.Root;
        if (!isBuilt) File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), source);
        return DataFlowAnalyzer.Analyze(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_TwiceTheSteps_GivesTwiceTheEdges(bool isBuilt)
    {
        var once = Analyze(Steps(40), isBuilt);
        var twice = Analyze(Steps(80), isBuilt);

        Assert.InRange(twice.Edges.Count, once.Edges.Count, 2 * once.Edges.Count);
        var slice = Assert.Single(twice.Slices);
        Assert.InRange(slice.NodeIds.Count, 82, int.MaxValue);
        Assert.InRange(slice.EdgeIds.Count, slice.NodeIds.Count - 1, 2 * slice.NodeIds.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_TwiceTheStoresAndReadersOfAField_GivesTwiceTheEdges(bool isBuilt)
    {
        var once = Analyze(StoresAndReaders(30), isBuilt);
        var twice = Analyze(StoresAndReaders(60), isBuilt);

        Assert.InRange(twice.Edges.Count, once.Edges.Count, 5 * once.Edges.Count / 2);
        Assert.Equal(30, SinkMethods(once));
        Assert.Equal(60, SinkMethods(twice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_CaughtValue_LeadsOnlyFromItsLastSteps(bool isBuilt)
    {
        var once = Analyze(Handlers(20), isBuilt);
        var twice = Analyze(Handlers(40), isBuilt);

        Assert.InRange((twice.Edges.Count - once.Edges.Count) / 20, 1, 10);
        Assert.Equal(40, twice.Slices.Count);
    }

    // The reader stands between the two stores, so it is analyzed before the second one.
    [Fact]
    public void BuildPackageReachability_StoreAfterTheReader_ListsTheReadersLine()
    {
        var result = Analyze(Usings + """
            static class Program
            {
                static string shared;
                static void First() { shared = Console.ReadLine(); }
                static void Use() { Process.Start(shared); }
                static void Second() { shared = System.Text.Json.JsonSerializer.Serialize(Console.ReadLine()); }
                static void Main() { }
            }
            """, isBuilt: true);

        var json = Assert.Single(TransparencyBuilder.BuildPackageReachability(result),
            package => package.Purl.Contains("System.Text.Json", StringComparison.Ordinal));
        Assert.Contains(json.SourceLocations, location => location.LineNumber == 7);
    }

    [Fact]
    public void DataFlows_FieldThatTakesTheCleanedLineAndThenTheLine_ReachesTheSink()
    {
        var result = Analyze(Usings + "using System.Text.RegularExpressions;\n" + """
            static class Program
            {
                static string shared;
                static void Store() { var line = Console.ReadLine(); shared = Regex.Escape(line); shared = line; }
                static void Use() { _ = new Regex(shared); }
                static void Main() { }
            }
            """, isBuilt: true);

        Assert.Equal("redos", Assert.Single(result.Slices).SinkCategory);
    }

    // The line has two kinds of taint here, and RandomNumberGenerator takes one of them away.
    [Fact]
    public void DataFlows_FieldThatTakesAValueWithoutAKindAndThenWithIt_ReportsTheKind()
    {
        using var tree = new TempTree("edge-growth-kinds");
        var patterns = Path.Combine(tree.Root, "patterns.json");
        File.WriteAllText(patterns, """
            { "sources": [{ "target": "source", "kind": "method", "pattern": "System.Console.ReadLine",
                            "category": "cli", "taintKinds": ["cli", "insecure-random"] }] }
            """);
        var path = EmitFixture.Emit(tree.Root, "App", Usings + "using System.Security.Cryptography;\n" + """
            static class Program
            {
                static string shared;
                static void Store()
                {
                    var line = Console.ReadLine();
                    shared = RandomNumberGenerator.GetString(line, 8);
                    shared = line;
                }
                static void Use() { Process.Start(shared); }
                static void Main() { }
            }
            """, "Program.cs");

        var slice = Assert.Single(DataFlowAnalyzer.Analyze(path, patterns, null).Slices,
            slice => slice.SinkCategory == "command");

        Assert.Equal(["cli", "insecure-random"], slice.TaintKinds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_FieldThatTakesAValueInTwoWays_HasAnEdgeFromEach()
    {
        var result = Analyze(Usings + """
            static class Program
            {
                static string shared;
                static void Store() { var line = Console.ReadLine(); shared = line.Trim(); shared = line; }
                static void Use() { Process.Start(shared); }
                static void Main() { }
            }
            """, isBuilt: true);

        var field = Assert.Single(result.Nodes, node => node.Kind == "Field");
        Assert.Equal(["Trim", "line"], result.Edges
            .Where(edge => edge.TargetId == field.Id && edge.Kind == "AssemblyFieldStore")
            .Select(edge => result.Nodes.Single(node => node.Id == edge.SourceId).Name)
            .Order(StringComparer.Ordinal));
    }

    private static int SinkMethods(DataFlowResult result)
    {
        var sinks = result.Slices.Select(slice => slice.SinkId).ToHashSet(StringComparer.Ordinal);
        return result.Nodes.Where(node => sinks.Contains(node.Id)).Select(node => node.MethodName).Distinct().Count();
    }

    [Fact]
    public void DataFlows_FieldThatIsStored_IsAStepBetweenStoresAndReaders()
    {
        var result = Analyze(StoresAndReaders(30), isBuilt: true);

        var field = Assert.Single(result.Nodes, node => node.Kind == "Field");
        Assert.Equal("shared", field.Name);
        Assert.Contains(result.Edges, edge => edge.TargetId == field.Id && edge.Kind == "AssemblyFieldStore");
        Assert.Contains(result.Edges, edge => edge.SourceId == field.Id);
        Assert.All(result.Edges, edge => Assert.NotEqual(edge.SourceId, edge.TargetId));
    }

    [Fact]
    public void BuildPackageReachability_ValueThatPassedAPackageEarlier_ListsTheLaterLinesToo()
    {
        var result = new DataFlowResult();
        string?[] purls = ["pkg:nuget/First@1.0.0", null, null, "pkg:nuget/Other@1.0.0"];
        for (var index = 0; index < purls.Length; index++)
        {
            result.Nodes.Add(new DataFlowNode { Id = $"n{index}", Kind = "Call", Name = "Step", Purl = purls[index] });
        }

        // First is passed on the way to line 20. Nothing leads from Other to there.
        result.Edges.Add(Edge("e1", "n0", "n1", 10));
        result.Edges.Add(Edge("e2", "n1", "n2", 20));
        result.Edges.Add(Edge("e3", "n1", "n3", 30));

        var lines = TransparencyBuilder.BuildPackageReachability(result).ToDictionary(package => package.Purl,
            package => package.SourceLocations.Select(location => location.LineNumber).Order().ToArray());

        Assert.Equal([10, 20, 30], lines["pkg:nuget/First@1.0.0"]);
        Assert.DoesNotContain(20, lines["pkg:nuget/Other@1.0.0"]);
    }

    private static DataFlowEdge Edge(string id, string source, string target, int line) => new()
    {
        Id = id,
        SourceId = source,
        TargetId = target,
        Kind = "Call",
        Path = "Program.cs",
        FileName = "Program.cs",
        LineNumber = line,
        ColumnNumber = 1
    };
}
