using Depscan;
using Depscan.Crypto;
using Depscan.DataFlow;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.References;
using Depscan.Source;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Review findings against the calls that do not bind cleanly (PR #169, issue #144's
///     machinery): a chain whose inner call failed gives no extra rows past it (R5), an
///     argument failure on a bridged project stays a candidate row (R6), typeless arguments
///     and ref keywords narrow the candidates (D1, D2), candidates past the per-file cap keep
///     their dead-code protection with the narrowed set (D3, D4), a candidate row renders its
///     argument list like the bound row of the same call (D5), a guess between several
///     candidates scores one (D7), and a dynamic call through an element access is named after
///     the accessed expression (R-c).
/// </summary>
public class UnboundCallReviewTests
{
    private const string Poison = "AppJson.Default.Order.Type.Name";

    private const string NetProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";

    private const string JsonContext = """
public record Order(int Id);

[System.Text.Json.Serialization.JsonSerializable(typeof(Order))]
public partial class AppJson : System.Text.Json.Serialization.JsonSerializerContext;
""";

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-unbound-review-" + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, name), content);
    }

    private static bool IsCandidate(MethodCalls call) => call.EvidenceKind is AnalysisEvidenceKind.SourceCandidate or AnalysisEvidenceKind.SourceRoslynVirtualCandidate;

    private static string ProgramProject(string items = "") => items.Length == 0 ? NetProject : $"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
{items}
  </ItemGroup>
</Project>
""";

    [Fact]
    public void Methods_ChainPastAFailedCall_GivesNoExtraRows()
    {
        using var fixture = new TempDir();
        const string program = """
using System;
using System.Linq;

public static class Program
{
    public static void Main()
    {
        var rows = new[] { 1 }.Where(x => AppJson.Default.Order.Type.Name == "a").Select(x => x + 1).ToList();
        Console.WriteLine(rows.Count);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Where names its candidates; Select names none because its receiver failed, and
        // ToList sits on that failed call, so neither gives a row past Where.
        Assert.Single(slice.MethodCalls!, call => call.FileName == "Program.cs" && IsCandidate(call) && call.CalledMethod!.Contains("Where", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.MethodCalls!, call => call.FileName == "Program.cs" && call.CalledMethod!.Contains("Select", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.MethodCalls!, call => call.FileName == "Program.cs" && call.CalledMethod!.Contains("ToList", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("Semantic binding failed for 2", StringComparison.Ordinal));
    }

    // Issue #174: `?.ToList()` on a failed Select kept a SourceUnresolved row of its own
    // when another `?.` followed in the chain, because the receiver of a `?.` call was read
    // from the nearest conditional access above it — the inner one, whose expression is the
    // ToList call itself. The chain walk now takes each call's receiver through its own
    // conditional access, so every shape — a second `?.`, a `?[`, a call between them —
    // gives no row past the failed Select. On the builds that carry the #177 chain rewrite
    // this already held; the test pins it against a receiver read that regresses.
    [Fact]
    public void Methods_ConditionalChainPastAFailedSelect_GivesNoUnresolvedRows()
    {
        using var fixture = new TempDir();
        const string probes = """
using System.Collections.Generic;
using System.Linq;

public static class Probes
{
    public static int? OneConditional() => new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name)?.ToList().Count;

    public static int? TwoConditionals() => new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name)?.ToList()?.Count;

    public static int? SkipChain() => new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name)?.Skip(0)?.ToList()?.Count;

    public static int? IndexChain() => new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name)?.ToList()?[0]?.Length;
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Probes.cs", probes);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The fixture really reproduces the failure: each Select is a candidate row, and the
        // calls past it are OnFailedInnerCall sites with no row of their own.
        Assert.Equal(4, slice.MethodCalls!.Count(call => call.FileName == "Probes.cs" && IsCandidate(call) && call.CalledMethod!.Contains("Select", StringComparison.Ordinal)));
        Assert.DoesNotContain(slice.MethodCalls!, call => call.FileName == "Probes.cs" && call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        Assert.DoesNotContain(slice.MethodCalls!, call => call.FileName == "Probes.cs" &&
            (call.CalledMethod!.Contains("Enumerable.ToList", StringComparison.Ordinal) || call.CalledMethod!.Contains("Enumerable.Skip", StringComparison.Ordinal)));
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("Semantic binding failed for", StringComparison.Ordinal));
    }

    [Fact]
    public void Classify_LongChainPastAFailedCall_WalksEachCallOnce()
    {
        const int links = 3000;
        var source = "using System.Linq;\npublic static class P { public static object M() => new[] { 1 }.Where(x => Missing.Value == \"a\")"
            + string.Concat(Enumerable.Repeat("\n.Select(x => x)", links)) + ".ToList(); }\n";
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Chain", [tree], FrameworkReferences.Current.References.Select(entry => (Microsoft.CodeAnalysis.MetadataReference)entry.Reference));
        var model = compilation.GetSemanticModel(tree);
        var memo = new UnboundCallMemo();

        // Every Select and the ToList sit on the failed Where. Classifying them outermost first,
        // as the walkers visit them, must walk each call of the chain about once, not once per
        // call above it.
        var kinds = DedicatedStack.Run("chain-test", () => tree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Select(invocation => UnboundCalls.Classify(model, invocation, method => method.ToDisplayString(), lateBound: false, memo).Kind)
            .ToList());

        Assert.Equal(links + 1, kinds.Count(kind => kind == UnboundCallKind.OnFailedInnerCall));
        Assert.InRange(memo.WalkSteps, links, links + 2);
    }

    [Fact]
    public void Methods_ChainThroughWrappers_GivesNoExtraRows()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public class Wrapped { }

public static class Program
{
    public static Wrapped G(object value) => new Wrapped();
    public static Wrapped G(int value) => new Wrapped();

    public static void Main()
    {
        var not = (!G(AppJson.Default.Order.Type.Name).NoSuchFlag()).NoSuchOne();
        var element = G(AppJson.Default.Order.Type.Name)[0].NoSuchTwo();
        var forgiven = G(AppJson.Default.Order.Type.Name)!.NoSuchThree();
        var first = new[] { 1 }.Where(x => AppJson.Default.Order.Type.Name == "a").FirstOrDefault()!.NoSuchFour();
        Console.WriteLine(not + (element ? 1 : 0) + forgiven + first);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Each G call names its candidates; the members after a logical not, an element access
        // or a null-forgiving `!` on the failed call name no candidates of their own, and none
        // of them gives a row.
        Assert.Equal(3, slice.MethodCalls!.Count(call => call.FileName == "Program.cs" && IsCandidate(call) && call.CalledMethod!.Contains("G(", StringComparison.Ordinal)));
        Assert.DoesNotContain(slice.MethodCalls!, call => call.FileName == "Program.cs" && call.CalledMethod!.Contains("NoSuch", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_ArgumentFailureIntoABridgedProject_IsKeptAsCandidates()
    {
        using var fixture = new TempDir();
        // The netstandard2.1 contract set comes from the NuGet cache or the SDK's packs folder,
        // as Dosai itself resolves it.
        Skip.If(FrameworkReferences.ResolveNetStandard21ReferenceAssemblies([NuGetCache()], FrameworkReferences.PackDirectories()) is null,
            "NETStandard.Library.Ref is neither in the NuGet cache nor in the .NET packs folder");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Shared/Shared.csproj" />
  </ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
using System;

public static class Program
{
    public static void Main()
    {
        Console.WriteLine(SharedNs.Text.Clean(AppJson.Default.Order.Type.Name));
    }
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Json.cs", JsonContext);
        Write(System.IO.Path.Combine(fixture.Path, "Shared"), "Shared.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.1</TargetFramework>
    <Nullable>disable</Nullable>
  </PropertyGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "Shared"), "Text.cs", """
namespace SharedNs;
public static class Text
{
    public static string Clean(string value) => value;
    public static string Clean(object value) => value?.ToString() ?? string.Empty;
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "App", "obj"), "project.assets.json", """{"version":3,"targets":{"net11.0":{}},"project":{"restore":{"projectPath":"App.csproj"},"frameworks":{"net11.0":{}}}}""");
        Write(System.IO.Path.Combine(fixture.Path, "Shared", "obj"), "project.assets.json", """{"version":3,"targets":{"netstandard2.1":{}},"project":{"restore":{"projectPath":"Shared.csproj"},"frameworks":{"netstandard2.1":{}}}}""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The tree is restored and the argument is what failed, so the call keeps its
        // candidates instead of the unresolved row that advises restoring.
        var call = Assert.Single(slice.MethodCalls!, candidate => candidate.CalledMethod!.Contains("Clean", StringComparison.Ordinal));
        Assert.True(IsCandidate(call), call.EvidenceKind.ToString());
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("Unresolved:SharedNs.Text.Clean", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("Restoring the projects gives the call its target", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_TypelessArguments_NarrowTheCandidates()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public class Lib
{
    public void M(int a, string b) { }
    public void M(string a, string b) { }
    public void L(Func<int, int> f, string s) { }
    public void L(Action<int> f, int s) { }
}

public static class Program
{
    public static void Main()
    {
        var lib = new Lib();
        lib.M(null, AppJson.Default.Order.Type.Name);
        lib.L(x => x + 1, AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // null and default rule out the int first parameters; the lambda's result rules out
        // the void one; each call keeps exactly one candidate.
        var m = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("M(", StringComparison.Ordinal));
        Assert.Equal("Lib.M(string,string):void", m.TargetId);
        var l = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("L(", StringComparison.Ordinal));
        Assert.Equal("Lib.L(System.Func<int, int>,string):void", l.TargetId);
    }

    [Fact]
    public void Methods_RefKeywords_NarrowTheCandidates()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public class Lib
{
    public void R(int a, string s) { }
    public void R(ref int a, string s) { }
    public int Parse(string value, out int parsed) { parsed = 0; return 0; }
    public int Parse(string value, out long parsed) { parsed = 0; return 0; }
    public bool T(string s, out double v) { v = 0; return true; }
    public bool T(string s, out int v) { v = 0; return true; }
    public void Q(ref double a, string s) { }
    public void Q(ref int a, string s) { }
}

public static class Program
{
    public static void Main()
    {
        var lib = new Lib();
        var n = 0;
        lib.R(ref n, AppJson.Default.Order.Type.Name);
        long stored = lib.Parse(AppJson.Default.Order.Type.Name, out long v);
        lib.T(AppJson.Default.Order.Type.Name, out int w);
        lib.Q(ref n, AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The ref keyword fits only the ref parameter, and the declared out type only the
        // matching overload.
        var r = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("R(", StringComparison.Ordinal));
        Assert.Equal("Lib.R(ref int, string)", r.CalledMethod);
        Assert.Equal("Lib.R(int&,string):void", r.TargetId);
        var parse = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("Parse(", StringComparison.Ordinal));
        Assert.Equal("Lib.Parse(string, out long)", parse.CalledMethod);
        Assert.Equal("Lib.Parse(string,long&):int", parse.TargetId);
        // A ref or out argument passes by reference, so its type must be the parameter's own:
        // an int variable fits neither out double nor ref double, which an implicit
        // conversion would admit.
        var t = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("T(", StringComparison.Ordinal));
        Assert.Equal("Lib.T(string,int&):bool", t.TargetId);
        Assert.Equal(AnalysisEvidenceKind.SourceCandidate, t.EvidenceKind);
        var q = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("Q(", StringComparison.Ordinal));
        Assert.Equal("Lib.Q(int&,string):void", q.TargetId);
        Assert.Equal(AnalysisEvidenceKind.SourceCandidate, q.EvidenceKind);
    }

    [Fact]
    public void Methods_LambdaWhoseBodyFails_KeepsTheDelegateCandidatesOfItsArity()
    {
        using var fixture = new TempDir();
        const string program = """
using System;
using System.Linq;

public static class Lib
{
    public static void V(Func<int, bool> f) { }
    public static void V(string s) { }
    public static void W(Func<int, bool> f) { }
    public static void W(Func<int, int, bool> f) { }
}

public static class Program
{
    public static void Main()
    {
        Lib.V(x => AppJson.Default.Order.Type.Name == "a");
        Lib.W(x => AppJson.Default.Order.Type.Name == "a");
        var rows = new[] { 1 }.Where(x => AppJson.Default.Order.Type.Name == "a").ToList();
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The lambda's body does not bind, so Roslyn classifies no conversion for it at all;
        // its one parameter still rules out the string and the two-parameter delegate, and
        // each call keeps exactly one candidate.
        var v = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("V(", StringComparison.Ordinal));
        Assert.Equal("Lib.V(System.Func<int, bool>):void", v.TargetId);
        Assert.Equal(AnalysisEvidenceKind.SourceCandidate, v.EvidenceKind);
        var w = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("W(", StringComparison.Ordinal));
        Assert.Equal("Lib.W(System.Func<int, bool>):void", w.TargetId);
        Assert.Equal(AnalysisEvidenceKind.SourceCandidate, w.EvidenceKind);
        var where = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("Where", StringComparison.Ordinal));
        Assert.Equal(AnalysisEvidenceKind.SourceCandidate, where.EvidenceKind);
        Assert.Contains("System.Func<TSource, bool>", where.TargetId, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_PastTheCap_CandidatesKeepTheirDeadCodeProtection()
    {
        using var fixture = new TempDir();
        var sites = string.Join("\n", System.Linq.Enumerable.Range(0, 600).Select(i => $"        Gone.Thing{i}();"));
        var program = $$"""
using System;

public static class Helper
{
    public static void Run(string s, int t) { }
    public static void Run(int s, int t) { }
}

public class App
{
    public void Go()
    {
{{sites}}
        Helper.Run(AppJson.Default.Order.Type.Name, 1);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The call sits past the per-file cap, so it gives no row, but the candidate it names
        // is not reported as dead code.
        Assert.DoesNotContain(slice.MethodCalls!, call => call.CalledMethod!.Contains("Run", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId!.Contains("Helper.Run", StringComparison.Ordinal));
        // The cap's diagnostic counts the candidate site with the missing ones, and does not
        // call it unresolved.
        var cap = Assert.Single(slice.Diagnostics!, diagnostic => diagnostic.Contains("past the per-file cap", StringComparison.Ordinal));
        Assert.Contains("call site(s) that did not bind (a missing target, or candidates Roslyn named)", cap, StringComparison.Ordinal);
        Assert.DoesNotContain("unresolved call site(s)", cap, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_DeadCodeProtection_UsesTheNarrowedSet()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public static class Helper
{
    public static void Run(string s, int t) { }
}

public static class Other
{
    public static void Run(int a, int b, int c) { }
}

public static class Program
{
    public static void Main()
    {
        Helper.Run(AppJson.Default.Order.Type.Name, 1);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The three-argument overload is not a candidate the call admits, so it stays dead;
        // the two-argument one the call may reach is not.
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId!.Contains("Helper.Run", StringComparison.Ordinal));
        Assert.Contains(slice.DeadCode!, entry => entry.NodeId!.Contains("Other.Run", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_CandidateRows_RenderLikeBoundRows()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public static class Ext
{
    public static void Ex(this int x, string s) { }
    public static void Ex(this int x, int s) { }
    public static void Gx<T>(this T x, string s) { }
    public static void Gx<T>(this T x, int s) { }
}

public class Lib
{
    public void P(params int[] xs) { }
    public void P(string a, string b, string c) { }
}

public static class Program
{
    public static void Main()
    {
        5.Ex(1);
        5.Ex(AppJson.Default.Order.Type.Name);
        5.Gx(1);
        5.Gx(AppJson.Default.Order.Type.Name);
        var bound = new[] { 1 }.Where(x => x > 0);
        var failed = new[] { 1 }.Where(x => AppJson.Default.Order.Type.Name == "a");
        var lib = new Lib();
        lib.P(1, 2, 3);
        lib.P(1, 2, AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The same call renders the same row bound or candidate: the called method and the
        // parameter list of the target as the static extension method with its type arguments
        // (the receiver is its first parameter), one entry for a params parameter.
        foreach (var member in new[] { "Ext.Ex", "Ext.Gx", "Enumerable.Where" })
        {
            var boundRow = Assert.Single(slice.MethodCalls!, call => call.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect && call.TargetId!.Contains(member, StringComparison.Ordinal));
            var candidateRow = Assert.Single(slice.MethodCalls!, call => IsCandidate(call) && call.TargetId!.Contains(member, StringComparison.Ordinal));
            Assert.Equal(boundRow.TargetId, candidateRow.TargetId);
            Assert.Equal(boundRow.CalledMethod, candidateRow.CalledMethod);
            Assert.Equal(boundRow.Arguments, candidateRow.Arguments);
        }

        var boundP = Assert.Single(slice.MethodCalls!, call => call.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect && call.TargetId!.Contains("Lib.P(", StringComparison.Ordinal));
        var candidateP = Assert.Single(slice.MethodCalls!, call => IsCandidate(call) && call.TargetId!.Contains("Lib.P(", StringComparison.Ordinal));
        Assert.Equal(boundP.Arguments, candidateP.Arguments);
        Assert.Single(candidateP.Arguments!);
    }

    [Fact]
    public void Methods_AGuessBetweenCandidates_ScoresOne()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public static class Program
{
    public static void Main()
    {
        Console.WriteLine(AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Every WriteLine overload admits an argument that does not bind; the first in
        // ordinal order is a guess, so the row carries the virtual-candidate kind whose
        // reachability score is 1.
        var call = Assert.Single(slice.MethodCalls!, candidate => candidate.CalledMethod!.Contains("WriteLine", StringComparison.Ordinal));
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynVirtualCandidate, call.EvidenceKind);
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("SourceCandidate", StringComparison.Ordinal) && diagnostic.Contains("OverloadResolutionFailure", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public static void Run(string s) { }", 0)]
    [InlineData("", 1)]
    public void DataFlows_AGuessBetweenCandidates_GivesNoExploitChain(string otherOverload, int chains)
    {
        using var fixture = new TempDir();
        var program = $$"""
using System;
using System.Diagnostics;

public static class Helper
{
    {{otherOverload}}
    public static void Run(object o) { Process.Start(Console.ReadLine()); }
}

public static class Program
{
    public static void Main(string[] args)
    {
        Helper.Run(AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);

        var result = DataFlowAnalyzer.Analyze(fixture.Path, null);

        // With two overloads the call's argument admits both, and the first in ordinal order
        // (the object one, which holds the sink) is a guess: no exploit chain may run through
        // it. With one overload the call names its target, and the chain stands.
        Assert.Single(result.Slices);
        Assert.Equal(chains, result.ExploitChains.Count(chain => chain.CallPath.Contains("Helper.Run(object):void")));
    }

    [Fact]
    public void Methods_DynamicElementInvocation_IsNamedAfterTheReceiver()
    {
        using var fixture = new TempDir();
        const string program = """
using System;

public static class Program
{
    public static void Main()
    {
        dynamic handlers = new Action<string>[2];
        handlers[0](Console.ReadLine());
        handlers /* the getter */ . Get (
            ) [1](Console.ReadLine());
        handlers.Get(Console.ReadLine(), Console.ReadLine(), Console.ReadLine(), Console.ReadLine())[2](Console.ReadLine());
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The name keeps member names, calls and element accesses, never the spelling's
        // whitespace, comments or arguments, and a receiver longer than the bound names
        // nothing.
        var targets = slice.MethodCalls!.Where(candidate => candidate.EvidenceKind == AnalysisEvidenceKind.SourceCandidate)
            .Select(candidate => candidate.TargetId).Where(target => target!.EndsWith("[]", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Dynamic:[]", "Dynamic:handlers.Get()[]", "Dynamic:handlers[]"], targets);
    }

    [Theory]
    [InlineData("input.Exec(\"x\")", "input.Exec(AppJson.Default.Order.Type.Name)", 0)]
    [InlineData("input.Store(\"x\")", "input.Store(AppJson.Default.Order.Type.Name)", 1)]
    [InlineData("new Cmd(input).Run(\"x\")", "new Cmd(input).Run(AppJson.Default.Order.Type.Name)", 1)]
    public void DataFlows_CandidateSink_TakesTheReceiverTaintAsTheBoundCallDoes(string boundCall, string unboundCall, int slices)
    {
        // An instance call's receiver reaches a sink that admits it; an extension call's receiver
        // is the method's first parameter, which a "this" sink parameter does not name and a
        // sink parameter of its own name does.
        Assert.Equal(slices, ReceiverSinkSlices(boundCall));
        Assert.Equal(slices, ReceiverSinkSlices(unboundCall));
    }

    private static int ReceiverSinkSlices(string call)
    {
        using var fixture = new TempDir();
        var patternsPath = System.IO.Path.Combine(fixture.Path, "patterns.json");
        var program = $$"""
using System;

public static class Exten
{
    public static void Exec(this string value, string other) { }
    public static void Exec(this string value, int other) { }
    public static void Store(this string value, string other) { }
    public static void Store(this string value, int other) { }
}

public class Cmd
{
    public Cmd(string text) { }
    public void Run(string other) { }
    public void Run(int other) { }
}

public static class Program
{
    public static void Main()
    {
        var input = Console.ReadLine();
        {{call}};
    }
}
""";
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", program);
        File.WriteAllText(patternsPath, """
{ "sinks": [
  { "kind": "Method", "match": "Contains", "pattern": "Exten.Exec", "category": "sql", "sinkParameters": ["this"] },
  { "kind": "Method", "match": "Contains", "pattern": "Exten.Store", "category": "sql", "sinkParameters": ["value"] },
  { "kind": "Method", "match": "Contains", "pattern": "Cmd.Run", "category": "sql", "sinkParameters": ["this"] }
] }
""");

        return DataFlowAnalyzer.Analyze(fixture.Path, patternsPath).Slices.Count(slice => slice.SinkCategory == "sql");
    }

    [Fact]
    public void Methods_AllCommandsNameTheSameCandidate()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Caller.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Tools/Tools.csproj" />
  </ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Program.cs", """
using System;

namespace CallerNs;
public static class Program
{
    public static void Main()
    {
        Console.WriteLine(Tools.Helpers.Run(AppJson.Default.Order.Type.Name));
    }
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Helpers.cs", """
namespace Tools;
public static class Helpers
{
    public static string Run(string value) => value;
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Json.cs", JsonContext);
        Write(System.IO.Path.Combine(fixture.Path, "Tools"), "Tools.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "Tools"), "Helpers.cs", """
namespace Tools;
public static class Helpers
{
    public static string Run(string value) => value + "!";
    public static string Run(object value) => value?.ToString() ?? string.Empty;
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Two projects declare Tools.Helpers.Run; the copy in the caller's own project is the
        // target.
        var call = Assert.Single(slice.MethodCalls!, candidate => candidate.CalledMethod!.Contains("Run", StringComparison.Ordinal));
        Assert.Equal("Tools.Helpers.Run(string):string", call.TargetId);
    }

    [Fact]
    public void AllCommands_NameTheCallerProjectsCopy_WhenTheCopiesRenderDifferently()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Caller.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Tools/Tools.csproj" />
  </ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Program.cs", """
using System;

namespace CallerNs;
public static class Program
{
    public static void Main()
    {
        Console.WriteLine(MD5.Run(Console.ReadLine(), AppJson.Default.Order.Type.Name));
    }
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Tools.cs", """
public static class MD5
{
    public static string Run(string value, string other) => value;
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "Caller"), "Json.cs", JsonContext);
        Write(System.IO.Path.Combine(fixture.Path, "Tools"), "Tools.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "Tools"), "Tools.cs", """
public static class MD5
{
    public static string Run(string value, object other) => value + "!";
}
""");
        var patternsPath = System.IO.Path.Combine(fixture.Path, "patterns.json");
        File.WriteAllText(patternsPath, """
{ "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "MD5.Run", "category": "sql", "sinkParameters": ["value"] } ] }
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var flows = DataFlowAnalyzer.Analyze(fixture.Path, patternsPath);
        var crypto = CryptoAnalyzer.Analyze(fixture.Path);

        // Both projects declare MD5.Run; the two copies render different ids, and the object
        // one sorts first. Each command names the caller's own copy: methods as the target,
        // dataflows as the sink (crypto records neither copy any more, see below).
        var call = Assert.Single(slice.MethodCalls!, candidate => candidate.CalledMethod!.Contains("Run", StringComparison.Ordinal));
        Assert.Equal("MD5.Run(string,string):string", call.TargetId);
        var sinkIds = flows.Slices.Select(flow => flow.SinkId).ToHashSet();
        var sink = Assert.Single(flows.Nodes, node => sinkIds.Contains(node.Id) && node.Symbol!.StartsWith("MD5.Run(", StringComparison.Ordinal));
        Assert.Equal("MD5.Run(string,string)", sink.Symbol);
        // Crypto no longer records either copy as an MD5 operation: both are the tree's own
        // MD5 class, and a bound symbol is judged by the type it binds to, not by its name
        // carrying a crypto word (issue #182). The naming this test pins for crypto is
        // therefore by absence, where methods and dataflows above pin it by presence.
        Assert.DoesNotContain(crypto.Operations, operation => operation.Symbol == "MD5.Run(string,string)");
        Assert.DoesNotContain(crypto.Operations, operation => operation.Symbol == "MD5.Run(string,object)");
    }

    private static string NuGetCache() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
}
