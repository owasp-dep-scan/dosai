using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// Issue #162: on a built tree, `dataflows` reported one flow twice when the source pass and
// the IL pass anchor one of the flow's nodes on different lines. The source pass anchors a
// parameter on Roslyn syntax (the enclosing block's opening brace) and a sink on the
// invocation, while the IL pass anchors both on PDB sequence points (the statement's start),
// so a cross-pass dedupe key that holds line numbers never matched and both passes' slices
// survived. docs/commands.md documents the contract: on a built tree each flow is reported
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

    // Compound statements whose headers hold a chain's first sink while an embedded statement
    // holds its second (an if condition, a using header). The source walk reports each chain
    // at its first sink, so the claim must cover the header part alone: a claim of the whole
    // statement would swallow the embedded statement's call site, and the flow only the
    // assembly pass finds would disappear (one slice where each site owes one).
    private const string CompoundStatementSource = """
        namespace FlowApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                InIf(args[0]);
                InUsing(args[1]);
            }

            public static void InIf(string input)
            {
                if (System.Diagnostics.Process.Start(input) != null)
                {
                    System.Diagnostics.Process.Start(input);
                }
            }

            public static void InUsing(string input)
            {
                using (var started = System.Diagnostics.Process.Start(input))
                {
                    System.Diagnostics.Process.Start(input);
                }
            }
        }
        """;

    private const string FixedStatementSource = """
        using System.Diagnostics;

        namespace FlowApp;

        public static unsafe class Program
        {
            public static void Main(string[] args)
            {
                InFixed(args[0]);
            }

            public static void InFixed(string input)
            {
                fixed (char* name = Process.Start(input).ProcessName)
                {
                    Process.Start(input);
                }
            }
        }
        """;

    private const string UnsafeProjectSource = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
          </PropertyGroup>
        </Project>
        """;

    // Compound statements whose header expression starts below the keyword (after `if (`,
    // `else if (`, `while (`, `lock (`, `switch (`, and a do statement's `while (`): the
    // assembly pass anchors the call on the keyword's line while the source pass anchors it
    // on the call's own line, so the claim must span both. One method per shape, each
    // reporting its flow once, and the if shape also calls from its embedded statement, whose
    // flow only the assembly pass claims and the keyword-line claim must not swallow.
    private const string KeywordLineBreakSource = """
        namespace FlowApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                InIf(args[0]);
                InElseIf(args[1]);
                InWhile(args[2]);
                InLock(args[3]);
                InSwitch(args[4]);
                InDo(args[5]);
            }

            public static void InIf(string input)
            {
                if (
                    System.Diagnostics.Process.Start(input) != null)
                {
                    System.Diagnostics.Process.Start(input);
                }
            }

            public static void InElseIf(string input)
            {
                if (false)
                {
                }
                else if (
                    System.Diagnostics.Process.Start(input) != null)
                {
                }
            }

            public static void InWhile(string input)
            {
                while (
                    System.Diagnostics.Process.Start(input) != null)
                {
                    break;
                }
            }

            public static void InLock(string input)
            {
                lock (
                    System.Diagnostics.Process.Start(input) ?? new object())
                {
                }
            }

            public static void InSwitch(string input)
            {
                switch (
                    System.Diagnostics.Process.Start(input)?.ExitCode)
                {
                    case 0:
                        break;
                }
            }

            public static void InDo(string input)
            {
                do
                {
                }
                while (
                    System.Diagnostics.Process.Start(input) != null);
            }
        }
        """;

    // The Visual Basic twin of the split statement: the sink call starts on the statement's
    // continuation line, so the source pass anchors the sink there and the assembly pass at the
    // Dim line, and only a claim of the whole statement spans them both.
    private const string ContinuationLineVisualBasicSource = """
        Imports System.Diagnostics

        Public Module Program

            Public Sub Main(ByVal args As String())
                Run(args(0))
            End Sub

            Public Sub Run(ByVal input As String)
                Dim started As Process =
                    Process.Start(input)
            End Sub

        End Module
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
        AssertEachFlowReportedOnce(AnalyzeFlows(CorpusLocation.PathOrSkip("issue162-paramlines")));
    }

    // The fixture must hold the shapes the issue reproduces with, so the once-per-flow
    // assertion above cannot pass for lack of the defect: the parameter source flowing into a
    // sink both passes find, the flow whose sink statement runs over two lines, and the second
    // call of one sink name from one chain, whose flow only the assembly pass claims (the
    // source walk reports a chain at its first sink).
    [SkippableFact]
    public void DataFlows_BuiltTree_ParameterAndSplitStatementFlowsAreFound()
    {
        var flows = AnalyzeFlows(CorpusLocation.PathOrSkip("issue162-paramlines"));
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
    // lines was dropped as a duplicate even while the key held lines, so the duplicates of the
    // report came from the key's line components and not from a broken cross-pass handover.
    [SkippableFact]
    public void DataFlows_BuiltTree_SameLineFlow_IsReportedOnce()
    {
        var flows = AnalyzeFlows(CorpusLocation.PathOrSkip("issue162-paramlines"));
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
        using var fixture = new TempTree("issue162");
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
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), LineDirectiveSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), LineDirectiveSource);

        var flow = Assert.Single(AnalyzeFlows(fixture.Root), flow => flow.Key == "Program.cs|ReadLine|WriteAllText|cli|file|0");
        Assert.Equal("SourceRoslynDirect", flow.Sink.Evidence[0].Kind.ToString());
    }

    // The compound-statement fixture on a build emitted in process: each shape's embedded
    // statement keeps the flow only the assembly pass claims (lines 15 and 23, whose sink a
    // whole-statement span would swallow), beside the source pass's slice at the header's
    // sink, the chain's first (lines 13 and 21).
    [Fact]
    public void DataFlows_EmittedBuild_CompoundStatementHeadersClaimTheirPartAlone()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), CompoundStatementSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), CompoundStatementSource);

        var flows = AnalyzeFlows(fixture.Root);
        // The using header holds two source slices at one site: the source walk visits the
        // resource expression as the statement's expression and as the initializer's value, and
        // that double is older than issue #162 (the base build reports it too), so the
        // once-per-site assertion does not apply to this fixture and the rows are pinned as
        // they are.
        Assert.Equal(
            ["13 SourceRoslynDirect", "15 AssemblyIlDirect", "21 SourceRoslynDirect", "21 SourceRoslynDirect", "23 AssemblyIlDirect"],
            flows
                .Where(flow => flow.Key == "Program.cs|input|Start|input|command|0")
                .Select(flow => $"{flow.Sink.LineNumber} {(flow.Sink.Evidence.Count > 0 ? flow.Sink.Evidence[0].Kind.ToString() : "no evidence")}")
                .Order()
                .ToList());
    }

    [Fact]
    public void DataFlows_EmittedBuild_FixedStatementHeaderClaimsItsPartAlone()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), FixedStatementSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), UnsafeProjectSource);
        EmitFixture.EmitApplicationWithUnsafeCode(Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), "App",
            (Path.Combine(fixture.Root, "obj", "Release", "net11.0", "App.GlobalUsings.g.cs"), "global using System;\nglobal using System.IO;"),
            (Path.Combine(fixture.Root, "Program.cs"), FixedStatementSource));

        var flows = AnalyzeFlows(fixture.Root);
        Assert.Equal(
            ["14 SourceRoslynDirect", "16 AssemblyIlDirect"],
            flows
                .Where(flow => flow.Key == "Program.cs|input|Start|input|command|0")
                .Select(flow => $"{flow.Sink.LineNumber} {(flow.Sink.Evidence.Count > 0 ? flow.Sink.Evidence[0].Kind.ToString() : "no evidence")}")
                .Order()
                .ToList());
    }

    // The Visual Basic twin, on a build emitted in process: the continuation line's sink is the
    // chain's first and only reported site, once, by the source pass.
    [Fact]
    public void DataFlows_EmittedBuild_VisualBasicContinuationLineFlow_IsReportedOnce()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.vb"), ContinuationLineVisualBasicSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.vbproj"), ProjectSource);
        EmitFixture.EmitApplicationVisualBasic(Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), "App",
            (Path.Combine(fixture.Root, "Program.vb"), ContinuationLineVisualBasicSource));

        var flows = AnalyzeFlows(fixture.Root);
        AssertEachFlowReportedOnce(flows);
        // The sink sits on the continuation line (line 11) and the statement starts on the line
        // above, so only a claim of the whole statement drops the assembly pass's duplicate.
        var flow = Assert.Single(flows, flow => flow.Key == "Program.vb|input|Start|input|command|0");
        Assert.Equal(11, flow.Sink.LineNumber);
        Assert.Equal("SourceRoslynDirect", flow.Sink.Evidence[0].Kind.ToString());
    }

    // The keyword-plus-line-break shapes on a build emitted in process: each header's flow is
    // reported once, by the source pass, at the call's own line, the assembly pass's duplicate
    // on the keyword's line (the if, else if, while, lock, switch and do-while keywords) is
    // dropped, and the if shape's embedded call keeps its assembly-pass flow at its own line.
    [Fact]
    public void DataFlows_EmittedBuild_KeywordLineBreakHeaders_ClaimTheKeywordLineToo()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), KeywordLineBreakSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), KeywordLineBreakSource);

        var flows = AnalyzeFlows(fixture.Root);
        AssertEachFlowReportedOnce(flows);
        Assert.Equal(
            ["18 SourceRoslynDirect", "20 AssemblyIlDirect", "30 SourceRoslynDirect", "38 SourceRoslynDirect", "47 SourceRoslynDirect", "55 SourceRoslynDirect", "68 SourceRoslynDirect"],
            flows
                .Where(flow => flow.Key == "Program.cs|input|Start|input|command|0")
                .Select(flow => $"{flow.Sink.LineNumber} {(flow.Sink.Evidence.Count > 0 ? flow.Sink.Evidence[0].Kind.ToString() : "no evidence")}")
                .Order()
                .ToList());
    }

    // The review of the #162 batch found three more shapes where a second call sits inside
    // the first call's claimed span and lost its flow on a built tree: a `when` guard sink
    // claimed the whole switch (the default section's call vanished), a block lambda passed
    // to the claiming statement lost the call in its body, and the two arms of one
    // conditional anchored on the statement's first line so no span could tell them apart.
    // Each shape keeps both flows, once each: the guard and the lambda body by narrowing
    // the claim, the arms by consuming one claim per assembly flow.
    private const string SecondCallInClaimedStatementSource = """
        using System;
        using System.Diagnostics;
        public static class Program
        {
            public static void Main(string[] args)
            {
                TwoStatements();
                CaseGuard(1);
                LambdaInStatement();
                TwoArms(true);
            }
            public static void TwoStatements()
            {
                string command = Console.ReadLine();
                Process.Start(command);
                Process.Start(command);
            }
            public static void CaseGuard(int kind)
            {
                string command = Console.ReadLine();
                switch (kind)
                {
                    case 1 when Process.Start(command) != null:
                        break;
                    default:
                        Process.Start(command);
                        break;
                }
            }
            public static void LambdaInStatement()
            {
                string command = Console.ReadLine();
                Use(Process.Start(command), () =>
                {
                    Process.Start(command);
                });
            }
            public static Process TwoArms(bool quiet)
            {
                string command = Console.ReadLine();
                string arguments = string.Empty;
                return quiet
                    ? Process.Start(command)
                    : Process.Start(command, arguments);
            }
            private static void Use(Process process, Action later) { later(); }
        }
        """;

    [Fact]
    public void DataFlows_EmittedBuild_SecondCallInsideAClaimedStatement_KeepsItsFlow()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), SecondCallInClaimedStatementSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), SecondCallInClaimedStatementSource);

        var flows = AnalyzeFlows(fixture.Root);
        Assert.Equal(
            ["15 SourceRoslynDirect", "16 AssemblyIlDirect", "23 SourceRoslynDirect", "26 AssemblyIlDirect", "33 SourceRoslynDirect", "35 AssemblyIlDirect", "42 AssemblyIlDirect", "43 SourceRoslynDirect"],
            flows
                .Where(flow => flow.Slice.SinkCategory == "command")
                .Select(flow => $"{flow.Sink.LineNumber} {(flow.Sink.Evidence.Count > 0 ? flow.Sink.Evidence[0].Kind.ToString() : "no evidence")}")
                .Order()
                .ToList());
    }

    // The one-line form of the lambda shape: the lambda body and the claiming call share
    // the statement's line, so a line-range exclusion would unclaim the direct call too.
    // The exclusion is column-aware: the direct call keeps its claim, the body's call
    // keeps its flow, each once.
    private const string OneLineLambdaSource = """
        using System;
        using System.Diagnostics;
        public static class Program
        {
            public static void Main(string[] args)
            {
                string command = Console.ReadLine();
                Use(Process.Start(command), () => Process.Start(command));
            }
            private static void Use(Process process, Action later) { later(); }
        }
        """;

    [Fact]
    public void DataFlows_EmittedBuild_OneLineLambdaBesideTheClaimingCall_KeepsBothFlows()
    {
        using var fixture = new TempTree("issue162");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", "Release", "net11.0"));
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), OneLineLambdaSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        Emit(fixture, Path.Combine(fixture.Root, "bin", "Release", "net11.0", "App.dll"), OneLineLambdaSource);

        var flows = AnalyzeFlows(fixture.Root);
        Assert.Equal(
            ["8 AssemblyIlDirect", "8 SourceRoslynDirect"],
            flows
                .Where(flow => flow.Slice.SinkCategory == "command")
                .Select(flow => $"{flow.Sink.LineNumber} {(flow.Sink.Evidence.Count > 0 ? flow.Sink.Evidence[0].Kind.ToString() : "no evidence")}")
                .Order()
                .ToList());
    }

    private const string OneFlowSource = """
        using System.Diagnostics;

        namespace FlowApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                var command = Console.ReadLine();
                Process.Start(command);
            }
        }
        """;

    [Fact]
    public void DataFlows_DebugAndReleaseBuilds_EachFlowIsReportedOnce()
    {
        using var fixture = new TempTree("issue162");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), OneFlowSource);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ProjectSource);
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", configuration, "net11.0"));
            Emit(fixture, Path.Combine(fixture.Root, "bin", configuration, "net11.0", "App.dll"), OneFlowSource);
        }

        var flow = Assert.Single(AnalyzeFlows(fixture.Root), flow => flow.Key == "Program.cs|ReadLine|Start|cli|command|0");
        Assert.Equal("SourceRoslynDirect", flow.Sink.Evidence[0].Kind.ToString());
    }

    // The SDK's generated global usings (ImplicitUsings enabled by the fixture project) are a
    // separate document, as `dotnet build` produces them, so the program tree's lines stay the
    // fixture's lines.
    private static void Emit(TempTree fixture, string dllPath, string source) =>
        EmitFixture.EmitApplication(dllPath, "App",
            (Path.Combine(fixture.Root, "obj", "Release", "net11.0", "App.GlobalUsings.g.cs"), "global using System;\nglobal using System.IO;"),
            (Path.Combine(fixture.Root, "Program.cs"), source));
}
