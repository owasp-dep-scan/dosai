using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// Every sink a value reaches is a flow of its own, and a call keeps its flow when an argument or
// a parameter has a type the tree cannot resolve. The same program with the type declared says
// what the unresolved one has to report.
public sealed class SourceSinkCoverageTests
{
    private const string Project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""";

    private const string ManySinks = """
        using System.Diagnostics;

        public static class Program
        {
            static void First(string s) => Process.Start(s);
            static void Second(string s) => Process.Start(s);

            static void Main()
            {
                var m = Console.ReadLine()!;
                First(m);
                Second(m);
                Process.Start(m);
                Process.Start(m); Process.Start(m);
                foreach (var i in new[] { 1, 2 }) { Process.Start(m); }
                while (Console.KeyAvailable)
                {
                    Process.Start(m);
                }
            }
        }
        """;

    private const string Unresolved = """
        using System.Diagnostics;
        using Lib;

        public static class Program
        {
            static void Candidate(string c) => Process.Start(c, Extra.Text);
            static void Outer(string c) => Candidate(c);
            static void Outermost(string c) { var d = "x " + c; Outer(d); }
            static void Resolved(string c, string rest) { Process.Start(c, rest); }
            static void Forward(string c) { Resolved(rest: Extra.Text, c: c); }
            static void ToLog(string c) { Console.Write(c, Extra.Text); }
            static void Shell(this string c, string rest) { Process.Start(c, rest); }
            static void OtherArgument(string c) { Process.Start("ls", Extra.Make(c.Length)); }
            static void SecondOnly(string first, string c) { Process.Start(c); }

            static void ThroughCandidate() { var a = Console.ReadLine()!; Candidate(a); }
            static void ThroughTwo() { var a = Console.ReadLine()!; Outer(a); }
            static void ThroughThree() { var a = Console.ReadLine()!; Outermost(a); }
            static void ThroughForward() { var a = Console.ReadLine()!; Forward(a); }
            static void ThroughLog() { var a = Console.ReadLine()!; ToLog(a); }
            static void CallDoesNotBind() { var a = Console.ReadLine()!; Resolved(a, Extra.Text); }
            static void NamedOutOfOrder() { var a = Console.ReadLine()!; Resolved(rest: Extra.Text, c: a); }
            static void Extension() { var a = Console.ReadLine()!; a.Shell(Extra.Text); }
            static void CleanParameter() { var a = Console.ReadLine()!; SecondOnly(a, Extra.Text); }
            static void Main() { }
        }
        """;

    private const string Lib = """
        namespace Lib;
        public static class Extra { public static string Text => "x"; public static string Make(int n) => "y"; }
        """;

    [Fact]
    public void DataFlows_OneValueInManySinks_GivesOneSlicePerSink()
    {
        var flows = Flows(("Program.cs", ManySinks));

        Assert.Equal(
            ["11:First", "12:Second", "13:Start", "14:Start", "14:Start", "15:Start", "18:Start"],
            flows.Select(flow => $"{flow.Sink.LineNumber}:{flow.Sink.Name}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_UnresolvedArgumentType_KeepsTheFlowsOfTheResolvedProgram()
    {
        var resolved = Describe(Flows(("Program.cs", Unresolved), ("Lib.cs", Lib)));
        var unresolved = Describe(Flows(("Program.cs", Unresolved)));

        Assert.Equal(
            ["CallDoesNotBind:command", "Extension:command", "NamedOutOfOrder:command", "ThroughCandidate:command", "ThroughForward:command", "ThroughLog:log", "ThroughThree:command", "ThroughTwo:command"],
            unresolved);
        Assert.Equal(resolved, unresolved);
    }

    // No method is named for a call on an undeclared type, so its text decides, for a link of a
    // chain and for a call in its argument alike; a late-bound call names its candidates.
    [Fact]
    public void DataFlows_CallWithoutCandidatesOrLateBound_KeepsTheFlowThroughAHelper()
    {
        const string source = """
            using System.Diagnostics;
            using Lib;

            public static class Program
            {
                static object Markup(string text) => Html.Raw(text);
                static object Chained(string text) => Html.Raw("a").Html.Raw(text);
                static object Nested(string text) => Html.Raw(Html.Raw(text));
                static object Unrelated(string text) => Html.Encode(text);
                static void Late(dynamic text) { Process.Start(text); }

                static void ThroughMarkup() { var a = Console.ReadLine()!; Markup(a); }
                static void ThroughChain() { var a = Console.ReadLine()!; Chained(a); }
                static void ThroughNested() { var a = Console.ReadLine()!; Nested(a); }
                static void ThroughUnrelated() { var a = Console.ReadLine()!; Unrelated(a); }
                static void ThroughLate() { var a = Console.ReadLine()!; Late(a); }
                static void Main() { }
            }
            """;

        Assert.Equal(["ThroughChain:xss", "ThroughLate:command", "ThroughMarkup:xss", "ThroughNested:xss"], Describe(Flows(("Program.cs", source))));
    }

    [Fact]
    public void DataFlows_VisualBasicValueInManySinks_GivesOneSlicePerSink()
    {
        const string source = """
            Module Program
                Sub Main()
                    Dim m = System.Console.ReadLine()
                    System.Diagnostics.Process.Start(m)
                    System.Diagnostics.Process.Start(m)
                    While System.Console.KeyAvailable
                        System.Diagnostics.Process.Start(m)
                    End While
                End Sub
            End Module
            """;

        Assert.Equal([4, 5, 7], Flows(("Program.vb", source)).Select(flow => flow.Sink.LineNumber).Order());
    }

    [Fact]
    public void DataFlows_NamedArguments_AreFollowedByTheirParameter()
    {
        const string source = """
            using System.Diagnostics;

            public static class Program
            {
                static void Run(string label, string program) { Process.Start(program); }
                static void Tainted() { var a = Console.ReadLine()!; Run(program: a, label: "x"); }
                static void Clean() { var a = Console.ReadLine()!; Run(program: "ls", label: a); }
                static void Main() { }
            }
            """;

        var flow = Assert.Single(Flows(("Program.cs", source)));
        Assert.Equal(("Tainted", 1), (flow.Sink.MethodName, flow.Slice.SinkArgumentIndex));
    }

    [Fact]
    public void DataFlows_BuiltTree_ReportsEachSinkOnceAcrossBothPasses()
    {
        using var tree = new TempTree("source-sink-built");
        var document = Path.Combine(tree.Root, "Program.cs");
        var source = "using System;\n" + ManySinks;
        File.WriteAllText(document, source);
        File.WriteAllText(Path.Combine(tree.Root, "App.csproj"), Project);
        Directory.CreateDirectory(Path.Combine(tree.Root, "bin"));
        EmitFixture.EmitApplication(Path.Combine(tree.Root, "bin", "App.dll"), "App", (document, source));

        var result = DataFlowAnalyzer.Analyze(tree.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);

        Assert.Equal([12, 13, 14, 15, 15, 16, 19], result.Slices.Select(slice => nodes[slice.SinkId].LineNumber).Order());
    }

    private static List<string> Describe(IEnumerable<(DataFlowSlice Slice, DataFlowNode Sink)> flows) =>
        flows.Select(flow => $"{flow.Sink.MethodName}:{flow.Slice.SinkCategory}").Order(StringComparer.Ordinal).ToList();

    private static List<(DataFlowSlice Slice, DataFlowNode Sink)> Flows(params (string Name, string Source)[] files)
    {
        using var tree = new TempTree("source-sink-coverage");
        File.WriteAllText(Path.Combine(tree.Root, files[0].Name.EndsWith(".vb", StringComparison.Ordinal) ? "App.vbproj" : "App.csproj"), Project);
        foreach (var (name, source) in files)
        {
            File.WriteAllText(Path.Combine(tree.Root, name), source);
        }

        var result = DataFlowAnalyzer.Analyze(tree.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices.Select(slice => (slice, nodes[slice.SinkId])).ToList();
    }
}
