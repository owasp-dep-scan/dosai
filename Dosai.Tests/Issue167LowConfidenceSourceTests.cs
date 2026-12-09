using System.Text;
using Depscan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

// Issue #167: a slice whose source pattern is Low-confidence keeps Severity high.
// docs/pattern-packs.md promises that a match from a Low-confidence pattern is demoted one
// severity rank, and TransparencyBuilder.SeverityForPattern implements exactly that, but both
// AddSlice callers hand it the sink pattern only: the source pass reads the sink pattern's
// severity and confidence, the assembly pass builds its effective confidence from the sink
// pattern, and neither reads the source node's matched pattern although both passes record the
// matched patterns on the node. MintSource and the out-parameter seed mint the summary-seeded
// source patterns without the originating pattern's confidence, so a source one call away stays
// high too. The built-in WebForms control-name source carries Confidence Low, so the demotion
// moves severity on trees that never load a custom pattern file. The sink-side demotion already
// works, so the sink-Low test below is the report's control. Where source and sink confidences
// differ, the slice's Confidence row reads the lower of the two, and a source pattern's
// severity override stays unused because the report claims only the confidence: the closing
// tests pin that contract on today's code so the fix cannot drift from it.
public sealed class Issue167LowConfidenceSourceTests
{
    // The report's tree: a custom source pattern with Confidence Low on App.Feed.Next and a
    // plain command sink on App.Vault.Put.
    private const string DirectProgram = """
        namespace App;

        public static class Feed
        {
            public static string Next() => "x";
        }

        public static class Vault
        {
            public static void Put(string value) { }
        }

        public static class Program
        {
            public static void Main()
            {
                Vault.Put(Feed.Next());
            }
        }
        """;

    // The report's one-call-away tree: the slice starts at the node the method summary mints
    // for Wrap, the callee that returns the source.
    private const string WrappedProgram = """
        namespace App;

        public static class Feed
        {
            public static string Next() => "x";
        }

        public static class Vault
        {
            public static void Put(string value) { }
        }

        public static class Program
        {
            private static string Wrap() => Feed.Next();

            public static void Main()
            {
                Vault.Put(Wrap());
            }
        }
        """;

    // The report's built-in case, where the receiver-name fallback lives since issue #165: an
    // unbound read of a WebForms control field. The tree holds no reference assemblies, so the
    // field's type resolves to nothing and only the conventional name is left; the loop
    // variable the test used before is a bound local, which the fallback no longer judges.
    private const string WebFormsProgram = """
        using System.Diagnostics;

        namespace App;

        public class Page
        {
            private readonly System.Web.UI.WebControls.TextBox txtName = new System.Web.UI.WebControls.TextBox();

            public void Run()
            {
                System.Diagnostics.Process.Start(txtName.Text);
            }

            public static void Main()
            {
                new Page().Run();
            }
        }
        """;

    private const string WebFormsControlNamePattern = @"^(?:(?i:this|me)\.)?(?i:(txt|tbx?|textbox|ddl|dropdown|hdn|hidden|input)[A-Za-z0-9_]*)\.(Text|Value|SelectedValue)$";

    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private const string SourceLowPatterns = """
        {
          "sources": [ { "kind": "Method", "match": "Contains", "pattern": "App.Feed.Next", "category": "feed", "confidence": "Low" } ],
          "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "App.Vault.Put", "category": "command" } ]
        }
        """;

    private const string SinkLowPatterns = """
        {
          "sources": [ { "kind": "Method", "match": "Contains", "pattern": "App.Feed.Next", "category": "feed" } ],
          "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "App.Vault.Put", "category": "command", "confidence": "Low" } ]
        }
        """;

    private const string BothLowPatterns = """
        {
          "sources": [ { "kind": "Method", "match": "Contains", "pattern": "App.Feed.Next", "category": "feed", "confidence": "Low" } ],
          "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "App.Vault.Put", "category": "command", "confidence": "Low" } ]
        }
        """;

    private const string SourceSeverityOverridePatterns = """
        {
          "sources": [ { "kind": "Method", "match": "Contains", "pattern": "App.Feed.Next", "category": "feed", "severity": "low" } ],
          "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "App.Vault.Put", "category": "command" } ]
        }
        """;

    // The report's main case. Fails on the reported code: the slice reads "high Medium"
    // although the pattern that starts it is the Low-confidence one.
    [Fact]
    public void DataFlows_SourcePatternWithLowConfidence_DemotesSliceSeverity()
    {
        var result = Analyze(DirectProgram, SourceLowPatterns);

        // The fixture reproduces the report: the custom source pattern loaded with its
        // confidence, and the slice starts at the node that matched it.
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Pattern: "App.Feed.Next", Confidence: "Low" });
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern == "App.Feed.Next");

        Assert.True(slice.Severity == "medium",
            $"the slice from the Low-confidence source kept severity '{slice.Severity}': docs/pattern-packs.md demotes a Low-confidence match one rank, so it must read 'medium'");
        Assert.True(slice.Confidence == "Low",
            $"the slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the source pattern is the Low one");
    }

    // The report's one-call-away case: the slice starts at the summary node minted for Wrap,
    // whose pattern MintSource carries without the originating pattern's confidence, so the
    // demotion must reach the severity through the propagated confidence too.
    [Fact]
    public void DataFlows_SourcePatternOneCallAway_DemotesSliceSeverity()
    {
        var result = Analyze(WrappedProgram, SourceLowPatterns);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern == "App.Program.Wrap()");

        Assert.True(slice.Severity == "medium",
            $"the slice from the Low-confidence source one call away kept severity '{slice.Severity}': the minted source must carry the originating pattern's confidence so the demotion applies");
        Assert.True(slice.Confidence == "Low",
            $"the slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the originating pattern is the Low one");
    }

    // The report's built-binary case, the same flow through the assembly pass: it builds the
    // severity decision from the sink pattern alone today, so the IL slice keeps high. The
    // build is emitted in process, the way the corpus fixtures do it; the source file is then
    // removed so the source pass claims nothing and this pass's slice survives (the cross-pass
    // contract of issue #162).
    [Fact]
    public void DataFlows_BuiltAssemblyWithLowConfidenceSource_DemotesIlSliceSeverity()
    {
        using var fixture = new TempTree();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), Project);
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), DirectProgram);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), DirectProgram);
        File.Delete(Path.Combine(fixture.Root, "Program.cs"));
        var patternsPath = Path.Combine(fixture.Root, "patterns.json");
        File.WriteAllText(patternsPath, SourceLowPatterns);

        var result = DataFlowAnalyzer.Analyze(fixture.Root, patternsPath);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.True(slice.Summary?.StartsWith("Assembly IL", StringComparison.Ordinal) == true,
            $"expected the assembly pass's slice, got '{slice.Summary}'");
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern == "App.Feed.Next");
        Assert.Null(slice.Scope);

        Assert.True(slice.Severity == "medium",
            $"the assembly pass kept severity '{slice.Severity}' for the flow from the Low-confidence source: docs/pattern-packs.md demotes a Low-confidence match one rank, so it must read 'medium'");
        Assert.True(slice.Confidence == "Low",
            $"the IL slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the source pattern is the Low one");
    }

    // The report's built-in case: without any pattern file, the flow starts at the WebForms
    // control-name source (Confidence Low) and must come out medium. The fix moves severity on
    // every such row, on any tree whose control-shaped reads reach a high-severity sink.
    [Fact]
    public void DataFlows_WebFormsControlNameSource_DemotesSliceSeverity()
    {
        var result = Analyze(WebFormsProgram, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.Equal("webforms", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern == WebFormsControlNamePattern);

        Assert.True(slice.Severity == "medium",
            $"the slice from the built-in Low-confidence WebForms source kept severity '{slice.Severity}': docs/pattern-packs.md demotes a Low-confidence match one rank, so it must read 'medium'");
        Assert.True(slice.Confidence == "Low",
            $"the slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the built-in source pattern is the Low one");
    }

    // The out-parameter seed: a helper writes an out param from the Low-confidence source, the
    // caller's out local is seeded from the summary at the call, and the slice it starts keeps
    // the originating confidence only if the seed's pattern carries it.
    [Fact]
    public void DataFlows_OutParameterSeededFromLowConfidenceSource_DemotesSliceSeverity()
    {
        const string program = """
            namespace App;

            public static class Feed
            {
                public static string Next() => "x";
            }

            public static class Vault
            {
                public static void Put(string value) { }
            }

            public static class Program
            {
                private static void Load(out string value)
                {
                    value = Feed.Next();
                }

                public static void Main()
                {
                    Load(out var text);
                    Vault.Put(text);
                }
            }
            """;

        var result = Analyze(program, SourceLowPatterns);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        // The slice starts at the node the out-parameter seed minted for the call.
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern.StartsWith("App.Program.Load", StringComparison.Ordinal));

        Assert.True(slice.Severity == "medium",
            $"the slice from the out parameter seeded by the Low-confidence source kept severity '{slice.Severity}': the seed's pattern must carry the originating confidence so the demotion applies");
        Assert.True(slice.Confidence == "Low",
            $"the slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the originating pattern is the Low one");
    }

    // The member fact: one method assigns a field from the Low-confidence source, another reads
    // it and reaches the sink. The source minted for the read carries the assignment's
    // confidence only if the member fact recorded it.
    [Fact]
    public void DataFlows_MemberAssignedFromLowConfidenceSource_DemotesSliceSeverity()
    {
        const string program = """
            namespace App;

            public static class Feed
            {
                public static string Next() => "x";
            }

            public static class Vault
            {
                public static void Put(string value) { }
            }

            public sealed class Holder
            {
                private string _value = "";

                public void Load()
                {
                    _value = Feed.Next();
                }

                public void Run()
                {
                    Vault.Put(_value);
                }
            }

            public static class Program
            {
                public static void Main()
                {
                    var holder = new Holder();
                    holder.Load();
                    holder.Run();
                }
            }
            """;

        var result = Analyze(program, SourceLowPatterns);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices);
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        // The slice starts at the node minted for the read of the assigned field: the feed
        // category can only have come from the Low-confidence pattern behind the assignment.
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern.Contains("_value", StringComparison.Ordinal));

        Assert.True(slice.Severity == "medium",
            $"the slice from the member assigned by the Low-confidence source kept severity '{slice.Severity}': the member fact must carry the originating confidence so the demotion applies");
        Assert.True(slice.Confidence == "Low",
            $"the slice read confidence '{slice.Confidence}': it holds the lower of the source's and the sink's confidences, and the originating pattern is the Low one");
    }

    // The report's control: with the Low-confidence pattern on the sink instead, the demotion
    // applies and the slice reads medium Low. It passes on the reported code as well as on the
    // fix; it keeps the sink side honest while the source side changes.
    [Fact]
    public void DataFlows_SinkPatternWithLowConfidence_DemotesSliceSeverity()
    {
        var result = Analyze(DirectProgram, SinkLowPatterns);

        var slice = Assert.Single(result.Slices);
        Assert.Equal("feed", slice.SourceCategory);
        Assert.Equal("command", slice.SinkCategory);
        Assert.Equal("medium", slice.Severity);
        Assert.Equal("Low", slice.Confidence);
    }

    // A flow both whose endpoint patterns are Low demotes once, not once per endpoint. It
    // passes today (the sink side alone demotes); it guards the source-side change against
    // stacking a second demotion.
    [Fact]
    public void DataFlows_SourceAndSinkBothLow_DemotesOnce()
    {
        var result = Analyze(DirectProgram, BothLowPatterns);

        var slice = Assert.Single(result.Slices);
        Assert.Equal("medium", slice.Severity);
        Assert.Equal("Low", slice.Confidence);
    }

    // The settled contract on the source pattern's severity override: only a pattern's
    // confidence demotes a slice, because the report claims the confidence and not the
    // severity, so an override on the source alone leaves the sink category's severity in
    // place. It passes on the reported code and must survive the fix.
    [Fact]
    public void DataFlows_SourceSeverityOverrideWithoutLowConfidence_DoesNotDemote()
    {
        var result = Analyze(DirectProgram, SourceSeverityOverridePatterns);

        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Pattern: "App.Feed.Next", Severity: "low" });
        var slice = Assert.Single(result.Slices);
        Assert.Equal("high", slice.Severity);
        Assert.Equal("Medium", slice.Confidence);
    }

    private static DataFlowResult Analyze(string source, string? patternsJson)
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), source);
        string? patternsPath = null;
        if (patternsJson is not null)
        {
            patternsPath = Path.Combine(fixture.Root, "patterns.json");
            File.WriteAllText(patternsPath, patternsJson);
        }

        return DataFlowAnalyzer.Analyze(fixture.Root, patternsPath);
    }

    private static void Emit(TempTree fixture, string dllPath, string source)
    {
        var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference).ToList();
        var programTree = CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: Path.Combine(fixture.Root, "Program.cs"));
        var compilation = CSharpCompilation.Create("App",
            [programTree],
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

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dosai-issue167-" + Guid.NewGuid().ToString("N"));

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
