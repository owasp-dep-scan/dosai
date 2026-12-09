using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

// Issue #162: on a built tree, `dataflows` reported one flow twice when the source pass and
// the IL pass anchor one of the flow's nodes on different lines. The source pass anchors a
// parameter on Roslyn syntax (the enclosing block's opening brace) and a sink on the
// invocation, while the IL pass anchors both on PDB sequence points (the statement's start),
// so a cross-pass dedupe key that holds line numbers never matches and both passes' slices
// survive. docs/commands.md documents the contract: on a built tree each flow is reported
// once. The corpus fixture issue162-paramlines (Dosai.Tests/Corpus/setup.sh) holds the
// shapes the issue names, a parameter source and a statement split over two lines, plus two
// calls of one sink name from one chain, whose second flow only the IL pass claims, and its
// Ask method is the mechanism control whose nodes both passes place on the same lines.
public sealed class Issue162BuiltTreeFlowTests
{
    // The issue's tree with three shapes: Main's `args` is the parameter source whose node the
    // passes place on the brace and on the first statement, the ReadAllText statement runs over
    // two lines so the passes place its sink node on the continuation line and on the statement's
    // start, and Twice feeds two calls of one sink name from one parameter chain, where the
    // source walk reports the chain at its first sink and the second call's flow exists only in
    // the IL pass. Both sink calls taint one argument, so the two passes report the same
    // argument index. Ask is the same-line control.
    private const string ProgramSource = """
        namespace FlowApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                var text = args[0];
                File.WriteAllText(text, "x");
                var first =
                    File.ReadAllText(args[1]);
                _ = first;
            }

            public static void Twice(string input)
            {
                File.WriteAllText(input, "a");
                File.WriteAllText(input, "b");
            }

            public static void Ask()
            {
                var line = Console.ReadLine();
                File.WriteAllText(line, "x");
            }
        }
        """;

    private const string ProjectSource = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    // The report's fourth change: a #line directive maps the PDB's lines away from the source
    // pass's physical ones, so no line or span can match across the passes and the key alone
    // decides.
    private const string LineDirectiveSource = """
        namespace FlowApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                #line 200
                var text = Console.ReadLine() ?? "";
                File.WriteAllText(text, "x");
            }
        }
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // One entry per reported slice with its endpoints resolved. The cross-pass identity of the
    // flow leaves the line numbers out (the passes anchor differently by design), so the key
    // holds what `SliceFingerprint` holds without its line components: the tree-relative paths,
    // the endpoint names, the categories and the sink argument index. The sink statement a flow
    // ends at is named by the sink's own line, which separates two call sites of one sink name.
    private sealed record ReportedFlow(DataFlowNode Source, DataFlowNode Sink, DataFlowSlice Slice)
    {
        public string Key =>
            $"{Source.Path}|{Source.Name}|{Sink.Name}|{Slice.SourceCategory}|{Slice.SinkCategory}|{Slice.SinkArgumentIndex ?? -1}";

        public string Site =>
            $"{Key}|{Sink.Path}|{Sink.LineNumber}";

        public string Anchor =>
            $"{Source.Name} line {Source.LineNumber} to {Sink.Name} line {Sink.LineNumber} ({Evidence()})";

        private string Evidence() =>
            Sink.Evidence.Count > 0 ? Sink.Evidence[0].Kind.ToString() : Slice.Summary ?? "no evidence";
    }

    private static string CorpusPathOrSkip(string relative)
    {
        var path = Path.Combine(CorpusLocation.Root, relative);
        Skip.If(!Directory.Exists(path), $"Corpus app '{relative}' is not present. Run Dosai.Tests/Corpus/setup.sh to clone and build the pinned corpus (see Dosai.Tests/Corpus/README.md).");
        return path;
    }

    private static List<ReportedFlow> AnalyzeFlows(string path)
    {
        var result = JsonSerializer.Deserialize<DataFlowResult>(DataFlowAnalyzer.GetDataFlows(path), JsonOptions)!;
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return result.Slices
            .Select(slice => new ReportedFlow(nodes[slice.SourceId], nodes[slice.SinkId], slice))
            .OrderBy(flow => flow.Site, StringComparer.Ordinal)
            .ThenBy(flow => flow.Source.LineNumber)
            .ToList();
    }

    private static void AssertEachFlowReportedOnce(List<ReportedFlow> flows)
    {
        foreach (var group in flows.GroupBy(flow => flow.Site, StringComparer.Ordinal))
        {
            var first = group.First();
            Assert.True(group.Count() == 1,
                $"the flow '{first.Source.Name}' -> '{first.Sink.Name}' in {first.Source.Path} (categories {first.Slice.SourceCategory} -> {first.Slice.SinkCategory}, argument {first.Slice.SinkArgumentIndex ?? -1}, sink line {first.Sink.LineNumber}) was reported {group.Count()} times on a built tree, once per pass: {string.Join("; ", group.Select(flow => flow.Anchor))}");
        }
    }

    // The contract of docs/commands.md: on a built tree each flow is reported once, the source
    // pass claims its flows and the assembly pass drops its duplicates. The parameter flows of
    // the fixture are the ones the passes anchor differently, so a key that held lines kept
    // both passes' slices alive.
    [SkippableFact]
    public void DataFlows_BuiltTree_EachFlowIsReportedOnce()
    {
        AssertEachFlowReportedOnce(AnalyzeFlows(CorpusPathOrSkip("issue162-paramlines")));
    }

    // The fixture must hold the shapes the issue reproduces with, so the once-per-flow
    // assertion above cannot pass for lack of the defect: the parameter source flowing into a
    // sink both passes find, the flow whose sink statement runs over two lines, and the second
    // call of one sink name from one chain, whose flow only the assembly pass claims (the
    // source walk reports a chain at its first sink).
    [SkippableFact]
    public void DataFlows_BuiltTree_ParameterAndSplitStatementFlowsAreFound()
    {
        var flows = AnalyzeFlows(CorpusPathOrSkip("issue162-paramlines"));
        Assert.Contains(flows, flow => flow.Key == "Program.cs|args|WriteAllText|cli|file|0");
        // The split statement's sink the passes place on the continuation line and on the
        // statement's start: the span claim, not the sink line, decides its duplicate.
        Assert.Single(flows, flow => flow.Key == "Program.cs|args|ReadAllText|cli|file|0");
        Assert.Equal([16, 17], flows
            .Where(flow => flow.Key == "Program.cs|input|WriteAllText|input|file|0")
            .Select(flow => flow.Sink.LineNumber)
            .Order()
            .ToList());
    }

    // The mechanism control from the issue: a flow whose nodes both passes place on the same
    // lines is dropped as a duplicate today, so the duplicates above come from the line
    // components of the dedupe key and not from a broken cross-pass handover.
    [SkippableFact]
    public void DataFlows_BuiltTree_SameLineFlow_IsReportedOnce()
    {
        var flows = AnalyzeFlows(CorpusPathOrSkip("issue162-paramlines"));
        var sameLine = Assert.Single(flows, flow => flow.Key == "Program.cs|ReadLine|WriteAllText|cli|file|0");
        Assert.Equal("SourceRoslynDirect", sameLine.Sink.Evidence[0].Kind.ToString());
    }

    // The same contract on a build emitted in process, so the check runs where the corpus is
    // absent too: the tree holds the source, the project and the Release build (App.dll with
    // its portable PDB) the IL pass reads, exactly as a `dotnet build -c Release` of the corpus
    // fixture leaves it.
    [Fact]
    public void DataFlows_EmittedBuild_EachFlowIsReportedOnce()
    {
        using var fixture = new TempTree();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), ProgramSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), ProgramSource);

        var flows = AnalyzeFlows(fixture.Root);
        AssertEachFlowReportedOnce(flows);
        Assert.Contains(flows, flow => flow.Key == "Program.cs|args|WriteAllText|cli|file|0");
        // The split statement's flow: single even though the passes place its sink lines apart.
        Assert.Single(flows, flow => flow.Key == "Program.cs|args|ReadAllText|cli|file|0");
        Assert.Equal([16, 17], flows
            .Where(flow => flow.Key == "Program.cs|input|WriteAllText|input|file|0")
            .Select(flow => flow.Sink.LineNumber)
            .Order()
            .ToList());
    }

    // The report's fourth change, on a build emitted in process: the PDB carries the #line
    // mapping, so the IL pass places the flow's nodes on mapped lines no span of the source
    // pass can match, and the key alone decides.
    [Fact]
    public void DataFlows_EmittedBuild_LineDirectiveFlow_IsReportedOnce()
    {
        using var fixture = new TempTree();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), LineDirectiveSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), LineDirectiveSource);

        var flow = Assert.Single(AnalyzeFlows(fixture.Root), flow => flow.Key == "Program.cs|ReadLine|WriteAllText|cli|file|0");
        Assert.Equal("SourceRoslynDirect", flow.Sink.Evidence[0].Kind.ToString());
    }

    private static void Emit(TempTree fixture, string dllPath, string source)
    {
        var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference).ToList();
        var programTree = CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: Path.Combine(fixture.Root, "Program.cs"));
        // The SDK's generated global usings (ImplicitUsings enabled by the fixture project):
        // a separate document, as `dotnet build` produces, so the program tree's lines stay the
        // fixture's lines.
        var usingsTree = CSharpSyntaxTree.ParseText(SourceText.From("global using System;\nglobal using System.IO;", Encoding.UTF8), path: Path.Combine(fixture.Root, "obj", "Release", "net11.0", "App.GlobalUsings.g.cs"));
        var compilation = CSharpCompilation.Create("App",
            [usingsTree, programTree],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));
        using var dll = File.Create(dllPath);
        using var pdb = File.Create(Path.ChangeExtension(dllPath, ".pdb"));
        var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
    }

    private sealed class TempTree : IDisposable
    {
        public TempTree() => Directory.CreateDirectory(Root);

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dosai-issue162-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
