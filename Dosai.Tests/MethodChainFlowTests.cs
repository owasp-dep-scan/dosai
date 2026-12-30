using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A flow through many methods or fields does not depend on their number or on the order they are declared in
// (issue #200).
public sealed class MethodChainFlowTests
{
    private static readonly int[][] Orders = [.. Permutations([0, 1, 2, 3])];

    private static string Calls(string type, IReadOnlyList<int> order) => Chain(type, order,
        "public static void Start() => M0(Console.ReadLine());",
        number => $"static void M{number}(string p) => " +
                  $"{(number == order.Count - 1 ? "Process.Start" : $"M{number + 1}")}(p);");

    private static string Fields(string type, IReadOnlyList<int> order) => Chain(type, order,
        $"static string {string.Join(", ", order.Select(number => $"F{number}"))};\n" +
        "public static void Start() => F0 = Console.ReadLine();",
        number => $"public static void M{number}() => " +
                  $"{(number == order.Count - 1 ? $"Process.Start(F{number})" : $"F{number + 1} = F{number}")};");

    private static string Chain(string type, IReadOnlyList<int> order, string start, Func<int, string> member) =>
        $"static class {type}\n{{\n{start}\n{string.Join("\n", order.Select(member))}\n}}\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_FourLinks_AreFollowedInEveryOrder(bool isBuilt)
    {
        var types = Orders.SelectMany((order, index) =>
            new[] { Calls($"Calls{index:00}", order), Fields($"Fields{index:00}", order) }).ToArray();

        Assert.Equal(48, TypesWithSink(types, isBuilt).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_LongChain_IsFollowedToItsEnd(bool isBuilt)
    {
        int[] down = [.. Enumerable.Range(0, 200)];
        int[] up = [.. down.Reverse()];

        Assert.Equal(["CallsDown", "CallsUp", "FieldsDown", "FieldsUp"], TypesWithSink([
            Calls("CallsDown", down), Calls("CallsUp", up), Fields("FieldsDown", down), Fields("FieldsUp", up)
        ], isBuilt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_MethodsThatCallEachOther_AreFollowed(bool isBuilt)
    {
        const string recursive = """
            static class Recursive
            {
                public static void Start() => Even(Console.ReadLine(), "", 7);
                static void Even(string a, string b, int n) => Odd(b, a, n - 1);
                static void Odd(string a, string b, int n) { if (n > 0) Even(a, b, n - 1); else Process.Start(a); }
            }
            static class RecursiveClean
            {
                public static void Start() => Even("", 9, Console.ReadLine());
                static void Even(string a, int n, string unused) => Odd(a, n - 1, unused);
                static void Odd(string a, int n, string unused)
                {
                    if (n > 0) Even(a, n - 1, unused); else Process.Start(a);
                }
            }

            """;

        Assert.Equal(["Recursive"], TypesWithSink([recursive], isBuilt));
    }

    // Each method has to be visited once for every link: it reads what it wrote, in the wrong order.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_MethodThatNeedsAVisitForEachLink_IsFollowed(bool isBuilt)
    {
        const int links = 120;
        int[] numbers = [.. Enumerable.Range(0, links)];
        var shift = $$"""
            static class Shift
            {
                static string {{string.Join(", ", numbers.Select(number => $"F{number}"))}};
                public static void Start() { F0 = Console.ReadLine(); }
                public static void Move() { {{string.Concat(numbers.Skip(1).Reverse().Select(number => $"F{number} = F{number - 1}; "))}} }
                public static void Use() { Process.Start(F{{links - 1}}); }
            }

            """;
        // Hub calls a chain of each length, and the value goes into the longest one.
        var chains = string.Join("\n", Enumerable.Range(0, 60).SelectMany(length => Enumerable.Range(0, length + 1)
            .Select(link => $"static void C{length}_{link}(string p) => {(link == length ? "Process.Start" : $"C{length}_{link + 1}")}(p);")));
        var hub = $$"""
            static class Hub
            {
                public static void Start() => All({{string.Concat(Enumerable.Repeat("\"\", ", 59))}}Console.ReadLine());
                static void All({{string.Join(", ", Enumerable.Range(0, 60).Select(length => $"string a{length}"))}})
                {
                    {{string.Concat(Enumerable.Range(0, 60).Select(length => $"C{length}_0(a{length}); "))}}
                }
                {{chains}}
            }

            """;

        Assert.Equal(["Hub", "Shift"], TypesWithSink([shift, hub], isBuilt));
    }

    // RevisitLimit lets a method as long as Write be visited ten times.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_LongMethodAboveLinksThatStore_IsFollowed(bool isBuilt)
    {
        const int links = 14;
        var chain = Enumerable.Range(0, links).Select(number =>
            $"static string kept{number};\n" +
            $"static void M{number}(string p) {{ kept{number} = p; " +
            $"{(number == links - 1 ? "Process.Start" : $"M{number + 1}")}(p); }}");
        var report = string.Concat(Enumerable.Repeat(
            "note = mark + \"the next line of the report, for the log at the end\";\n", 330));
        var stores = $$"""
            static class Stores
            {
                public static void Start() => Write(Console.ReadLine());
                static void Write(string text)
                {
                    string note = "", mark = "* ";
                    {{report}}
                    M0(text);
                }
                {{string.Join("\n", chain)}}
            }

            """;

        Assert.Equal(["Stores"], TypesWithSink([stores], isBuilt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_ChainOfConstructors_IsFollowedToItsEnd(bool isBuilt)
    {
        const string constructors = """
            class K0 { public K0(string p) { new K1(p); } }
            class K1 { public K1(string p) { new K2(p); } }
            class K2 { public K2(string p) { new K3(p); } }
            class K3 { public K3(string p) { Process.Start(p); } }
            static class Constructors { public static void Start() => new K0(Console.ReadLine()); }

            """;

        Assert.Equal(["Constructors"], TypesWithSink([constructors], isBuilt));
    }

    // A store to one object says nothing about the same field of another one.
    [Fact]
    public void DataFlows_FieldOfAnotherObjectIsCleared_KeepsTheValue()
    {
        const string objects = """
            class Kept
            {
                string f;
                public static void Start() => new Kept().Run(new Kept(), Console.ReadLine());
                void Run(Kept o, string p) { o.f = p; this.f = ""; Process.Start(o.f); }
            }
            class Child
            {
                string f; Child child;
                public static void Start() => new Child().Run(Console.ReadLine());
                void Run(string p) { this.f = p; this.child.f = ""; Process.Start(this.f); }
            }

            """;

        Assert.Equal(["Child", "Kept"], TypesWithSink([objects], isBuilt: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_VisualBasicChain_IsFollowedToItsEnd(bool isBuilt)
    {
        const string source = """
            Imports System
            Imports System.Diagnostics
            Module Chain
                Sub Main()
                    First(Console.ReadLine(), "")
                End Sub
                Sub First(p As String, q As String)
                    q = p
                    Second(q)
                End Sub
                Sub Second(p As String)
                    Third(p)
                End Sub
                Sub Third(p As String)
                    Fourth(p)
                End Sub
                Sub Fourth(p As String)
                    Process.Start(p)
                End Sub
            End Module
            """;
        using var tree = new TempTree("method-chains-vb");
        var path = Path.Combine(tree.Root, isBuilt ? "Chains.dll" : "Chains.vb");
        if (isBuilt) EmitFixture.EmitApplicationVisualBasic(path, "Chains", ("Chains.vb", source));
        else File.WriteAllText(path, source);

        Assert.Equal(["Chain"], TypesWithSink(isBuilt ? path : tree.Root));
    }

    private static string[] TypesWithSink(string[] types, bool isBuilt)
    {
        using var tree = new TempTree("method-chains");
        var source = "using System;\nusing System.Diagnostics;\n" + string.Concat(types);
        var path = isBuilt ? EmitFixture.Emit(tree.Root, "Chains", source, "Chains.cs") : tree.Root;
        if (!isBuilt) File.WriteAllText(Path.Combine(tree.Root, "Chains.cs"), source);
        return TypesWithSink(path);
    }

    private static string[] TypesWithSink(string path)
    {
        var result = DataFlowAnalyzer.Analyze(path);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("visits"));
        // The sink of a flow is reported at the first call that leads to it.
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return [.. result.Slices.Select(slice => nodes[slice.SinkId].ClassName!).Distinct()
            .Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<int[]> Permutations(int[] items) => items.Length == 0
        ? [[]]
        : items.SelectMany(first => Permutations([.. items.Where(item => item != first)])
            .Select(rest => new[] { first }.Concat(rest).ToArray()));
}
