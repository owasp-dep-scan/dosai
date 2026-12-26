using Depscan.CallGraphs;
using Depscan.DataFlow;
using Depscan.Model;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #164: two overloads that differ only by the parameter passing convention
///     (<c>ref</c>/<c>out</c>/<c>in</c>) or by generic arity share one method id, because
///     <see cref="Depscan.Dosai.FormatMethodSignature" /> renders each parameter as its type alone and
///     takes the method name from Roslyn's <c>MetadataName</c>, which carries no generic arity
///     for methods. The report's own tree (its net10.0 target moved to net11.0) shows the
///     consequences the report observed: one id and one call-graph node for two declared
///     methods, the calls the never-called overload makes attributed to the called one, the
///     uncalled overload missing from <c>DeadCode</c>, and a <c>dataflows</c> exploit chain
///     from the cli entry point to the process start that lives only in the uncalled overload.
///     The id of a member with neither a passing convention nor type parameters keeps the
///     spelling it had before, which the anchor assertion pins.
/// </summary>
public class Issue164OverloadMethodIdTests
{
    private const string Project = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";

    /// <summary>The report's tree: <c>Main</c> calls the harmless overload, the sink sits in the never-called one.</summary>
    private const string RefOverloadProgram = """
using System.Diagnostics;

namespace Ids;

public static class Report
{
    public static void Run(int value) { }

    public static void Run(ref int value) { Process.Start(Console.ReadLine()!); }
}

public static class Program
{
    public static void Main(string[] args)
    {
        Report.Run(args.Length);
    }
}
""";

    /// <summary>The report's generic-arity variant, which produced the same false exploit chain.</summary>
    private const string GenericArityProgram = """
using System.Diagnostics;

namespace Ids;

public static class Report
{
    public static void Run<T>(int value) { }

    public static void Run<T1, T2>(int value) { Process.Start(Console.ReadLine()!); }
}

public static class Program
{
    public static void Main(string[] args)
    {
        Report.Run<int>(args.Length);
    }
}
""";


    private static void WriteTree(string root, string program)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(System.IO.Path.Combine(root, "App.csproj"), Project);
        File.WriteAllText(System.IO.Path.Combine(root, "Program.cs"), program);
    }

    /// <summary>The 1-based line of the first line of <paramref name="source" /> that contains <paramref name="marker" />.</summary>
    private static int LineOf(string source, string marker)
    {
        var lines = source.Split('\n');
        var index = Array.FindIndex(lines, line => line.Contains(marker, StringComparison.Ordinal));
        Assert.True(index >= 0, $"marker {marker} not found");
        return index + 1;
    }

    /// <summary>
    ///     The <c>SourceSignature</c> of each <c>Report.Run</c> row, read by the overload's
    ///     declaration line: the called overload's id and the uncalled overload's id.
    /// </summary>
    private static (string CalledId, string UncalledId) RunOverloadIds(MethodsSlice slice, string source, string calledMarker, string uncalledMarker)
    {
        var rows = slice.Methods!.Where(method => method.Name == "Run").ToList();
        Assert.Equal(2, rows.Count);
        var calledRow = Assert.Single(rows, method => method.LineNumber == LineOf(source, calledMarker));
        var uncalledRow = Assert.Single(rows, method => method.LineNumber == LineOf(source, uncalledMarker));
        return (calledRow.SourceSignature!, uncalledRow.SourceSignature!);
    }

    /// <summary>The report's convention variants: each <c>ref</c>/<c>out</c>/<c>in</c> twin beside its by-value overload, and the arity pair.</summary>
    private const string ConventionSource = """
namespace Ids;

public static class Report
{
    public static void Run(int value) { }
    public static void Run(ref int value) { }
}

public static class ReportOut
{
    public static void Run(int value) { }
    public static void Run(out int value) { value = 0; }
}

public static class ReportIn
{
    public static void Run(int value) { }
    public static void Run(in int value) { }
}

public static class Generics
{
    public static void Run<T>(int value) { }
    public static void Run<T1, T2>(int value) { }
}
""";

    /// <summary>
    ///     One member, one <see cref="GraphIdNormalizer.SignatureKey" /> across the id families:
    ///     the IL call graph spells a byref parameter with the same suffix as the source id
    ///     (<c>int&amp;</c>, the keywords <c>IlSignatureTypes</c> writes), and the assembly
    ///     inventory rows spell reflection's <c>Type.FullName</c> (<c>System.Int32&amp;</c>,
    ///     <c>System.Void</c>). Before the fix the source id carried no marker, so its key met
    ///     neither, and a template call site into a byref overload could not reach its source
    ///     node.
    /// </summary>
    [Fact]
    public void SignatureKey_ByRefOverload_MeetsTheIlAndInventorySpellings()
    {
        var sourceId = Assert.Single(RenderMethodIds(ConventionSource), pair => pair.Label == "Report.Run(ref int value)").Id;
        var sourceKey = GraphIdNormalizer.SignatureKey(sourceId);
        Assert.Equal(sourceKey, GraphIdNormalizer.SignatureKey("Ids.Report.Run(int&):void"));
        Assert.Equal(sourceKey, GraphIdNormalizer.SignatureKey("Ids.Report.Run(System.Int32&):System.Void"));
    }

    private static List<(string Label, string Id)> RenderMethodIds(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "issue164-ids",
            [tree],
            FrameworkReferences.Current.References.Select(entry => entry.Reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var model = compilation.GetSemanticModel(tree);
        return tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Select(declaration => (
                Label: (declaration.Parent as ClassDeclarationSyntax)!.Identifier.ValueText + "."
                    + declaration.Identifier.ValueText + declaration.TypeParameterList + declaration.ParameterList,
                Id: Depscan.Dosai.FormatMethodSignature((IMethodSymbol)model.GetDeclaredSymbol(declaration)!)))
            .ToList();
    }

    /// <summary>
    ///     The id family itself: <see cref="Depscan.Dosai.FormatMethodSignature" /> must give every one of
    ///     the report's eight overloads its own id. C# lets a class hold a <c>ref</c>/<c>out</c>/<c>in</c>
    ///     twin only beside its by-value overload (one convention per class, as the report tried
    ///     each), so each variant class carries the pair. On the code before the fix every pair
    ///     renders one id, because the passing convention never reaches the rendered parameter
    ///     types and <c>MetadataName</c> carries no generic arity for methods.
    /// </summary>
    [Fact]
    public void MethodIds_OverloadsDifferingOnlyByPassingConventionOrArity_GetDistinctIds()
    {
        var ids = RenderMethodIds(ConventionSource);
        var collapsed = ids.GroupBy(pair => pair.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key} covers {string.Join(", ", group.Select(pair => pair.Label))}")
            .ToList();
        Assert.True(ids.Select(pair => pair.Id).Distinct(StringComparer.Ordinal).Count() == ids.Count,
            "overloads collapsed into one method id: " + string.Join("; ", collapsed));

        // The by-value, non-generic overload keeps the spelling the issue observed, which the
        // fix must not shift: the alignment obligations (the IL id spellings and the template
        // call-site matcher) match against it.
        Assert.Equal("Ids.Report.Run(int):void", Assert.Single(ids, pair => pair.Label == "Report.Run(int value)").Id);
        // The passing convention rides in the parameter type as the IL signature decoder spells
        // it, and the arity rides on the method name as metadata spells it.
        Assert.Equal("Ids.Report.Run(int&):void", Assert.Single(ids, pair => pair.Label == "Report.Run(ref int value)").Id);
        Assert.Equal("Ids.ReportOut.Run(int&):void", Assert.Single(ids, pair => pair.Label == "ReportOut.Run(out int value)").Id);
        Assert.Equal("Ids.ReportIn.Run(int&):void", Assert.Single(ids, pair => pair.Label == "ReportIn.Run(in int value)").Id);
        Assert.Equal("Ids.Generics.Run`1(int):void", Assert.Single(ids, pair => pair.Label == "Generics.Run<T>(int value)").Id);
        Assert.Equal("Ids.Generics.Run`2(int):void", Assert.Single(ids, pair => pair.Label == "Generics.Run<T1, T2>(int value)").Id);
    }

    /// <summary>
    ///     The report's tree through the <c>methods</c> slice: two declared <c>Run</c> methods
    ///     with distinct ids, a call-graph node per method, <c>Main</c>'s call landing on the
    ///     by-value overload, the body calls of the never-called <c>ref</c> overload starting at
    ///     its own node, and that overload listed in <c>DeadCode</c>.
    /// </summary>
    [Fact]
    public void Methods_RefOverload_GetsItsOwnNodeCallsAndDeadCode()
    {
        using var fixture = new TempTree("issue164");
        WriteTree(fixture.Root, RefOverloadProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (valueId, refId) = RunOverloadIds(slice, RefOverloadProgram,
            "public static void Run(int value)", "public static void Run(ref int value)");
        Assert.NotEqual(valueId, refId);

        var runNodes = slice.CallGraph!.Nodes.Where(node => node.Name == "Run").ToList();
        Assert.Equal(2, runNodes.Count);
        Assert.Contains(runNodes, node => node.Id == valueId);
        Assert.Contains(runNodes, node => node.Id == refId);

        // Main calls Report.Run(args.Length), which binds the by-value overload (the line also
        // carries the Array.get_Length edge of args.Length, so the Run edge is picked by target).
        var callLine = LineOf(RefOverloadProgram, "Report.Run(args.Length)");
        var mainEdge = Assert.Single(slice.CallGraph!.Edges,
            edge => edge.Path == "Program.cs" && edge.CallLocation.LineNumber == callLine && edge.TargetId.Contains("Report.Run", StringComparison.Ordinal));
        Assert.Equal(valueId, mainEdge.TargetId);
        Assert.NotEqual(refId, mainEdge.TargetId);

        // The ReadLine and Process.Start calls sit in the ref overload's body at its own line;
        // before the fix they start at the shared node, which is the by-value overload's id.
        var bodyLine = LineOf(RefOverloadProgram, "Process.Start(Console.ReadLine()!)");
        var bodyEdges = slice.CallGraph!.Edges
            .Where(edge => edge.Path == "Program.cs" && edge.CallLocation.LineNumber == bodyLine)
            .ToList();
        Assert.Equal(2, bodyEdges.Count);
        foreach (var edge in bodyEdges)
        {
            Assert.Equal(refId, edge.SourceId);
            Assert.NotEqual(valueId, edge.SourceId);
        }

        // The never-called overload is dead code; the called one is not.
        Assert.Contains(slice.DeadCode!, entry => entry.NodeId == refId);
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == valueId);
    }

    /// <summary>
    ///     The report's dataflows reproduction: the sink carries the shared id, so the exploit
    ///     chain walks from the cli entry point into a method <c>Main</c> never calls. The sink
    ///     must carry the ref overload's own id, and no exploit chain may exist; the flow inside
    ///     the uncalled overload itself stays reported.
    /// </summary>
    [Fact]
    public void DataFlows_SinkInTheUncalledRefOverload_IsNotChainedToTheEntryPoint()
    {
        using var fixture = new TempTree("issue164");
        WriteTree(fixture.Root, RefOverloadProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (valueId, refId) = RunOverloadIds(slice, RefOverloadProgram,
            "public static void Run(int value)", "public static void Run(ref int value)");
        Assert.NotEqual(valueId, refId);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var sink = Assert.Single(result.Nodes, node => (node.Code ?? string.Empty).Contains("Process.Start", StringComparison.Ordinal));
        Assert.True(sink.Properties.TryGetValue("methodId", out var sinkMethodId), "the sink node carries no methodId");
        Assert.Equal(refId, sinkMethodId);
        Assert.NotEqual(valueId, sinkMethodId);
        Assert.Contains(result.Slices, sliceRow => sliceRow.SinkId == sink.Id);

        Assert.True(result.ExploitChains.Count == 0,
            "an exploit chain was built from the cli entry point to the sink in the never-called overload: "
            + string.Join("; ", result.ExploitChains.Select(chain => $"{chain.Summary} {string.Join(" <- ", chain.CallPath)}")));
    }

    /// <summary>
    ///     The report's generic-arity variant: <c>Run&lt;T&gt;</c> is called and the sink sits in
    ///     the never-called <c>Run&lt;T1,T2&gt;</c>, whose name <c>MetadataName</c> renders
    ///     without its arity. The two ids must come apart, and the sink must not chain to the
    ///     entry point.
    /// </summary>
    [Fact]
    public void DataFlows_SinkInTheUncalledGenericArityOverload_IsNotChainedToTheEntryPoint()
    {
        using var fixture = new TempTree("issue164");
        WriteTree(fixture.Root, GenericArityProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (calledId, uncalledId) = RunOverloadIds(slice, GenericArityProgram,
            "public static void Run<T>(int value)", "public static void Run<T1, T2>(int value)");
        Assert.NotEqual(calledId, uncalledId);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var sink = Assert.Single(result.Nodes, node => (node.Code ?? string.Empty).Contains("Process.Start", StringComparison.Ordinal));
        Assert.True(sink.Properties.TryGetValue("methodId", out var sinkMethodId), "the sink node carries no methodId");
        Assert.Equal(uncalledId, sinkMethodId);
        Assert.NotEqual(calledId, sinkMethodId);
        Assert.Contains(result.Slices, sliceRow => sliceRow.SinkId == sink.Id);

        Assert.True(result.ExploitChains.Count == 0,
            "an exploit chain was built from the cli entry point to the sink in the never-called overload: "
            + string.Join("; ", result.ExploitChains.Select(chain => $"{chain.Summary} {string.Join(" <- ", chain.CallPath)}")));
    }

    // The review's assembly-only half: a scan of the build output alone gave the three
    // Arity overloads one node, because the reflection inventory built its id from Name,
    // which spells no arity. Source ids carry the marker since the #164 fix; assembly ids
    // must too, or the same class has one identity per pass.
    private const string AritySource = """
        namespace ArityApp;

        public static class C
        {
            public static void Arity() { }
            public static void Arity<T>() { }
            public static void Arity<T, U>() { }
            public static void Main2() { Arity(); Arity<string>(); Arity<int, string>(); }
        }

        public static class Program { public static void Main() { C.Main2(); } }
        """;

    [Fact]
    public void Methods_AssemblyOnlyScan_ArityOverloads_GetDistinctNodes()
    {
        using var fixture = new TempTree("issue164");
        var outDir = Path.Combine(fixture.Root, "built");
        Directory.CreateDirectory(outDir);
        EmitFixture.EmitApplication(Path.Combine(outDir, "App.dll"), "App",
            (Path.Combine(outDir, "Program.cs"), AritySource));

        var slice = Depscan.Dosai.GetMethodsSlice(outDir);

        var arityIds = slice.Methods!
            .Where(method => method.Name == "Arity")
            .Select(method => method.Identity?.Id)
            .ToList();
        Assert.Equal(
            ["ArityApp.C.Arity():System.Void", "ArityApp.C.Arity`1():System.Void", "ArityApp.C.Arity`2():System.Void"],
            arityIds.OrderBy(id => id, StringComparer.Ordinal).ToList());
        var arityNodes = slice.CallGraph!.Nodes.Where(node => node.Name == "Arity").Select(node => node.Id).ToList();
        Assert.Equal(3, arityNodes.Distinct(StringComparer.Ordinal).Count());
    }
}
