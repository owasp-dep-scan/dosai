using Depscan;
using Depscan.Model;
using Depscan.References;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #174: the receiver of a <c>?.</c> call is the expression of the conditional access
///     that holds the call, not of the one the call heads. A call on the result of a failed call
///     gives no row of its own, through every wrapper the receiver may wear, and a call that has
///     no binding for a reason of its own keeps its <c>SourceUnresolved</c> row whatever
///     follows it in the chain.
/// </summary>
public sealed class FailedChainReceiverTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>disable</Nullable>
            <ImplicitUsings>disable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    private const string Context = """
        using System.Text.Json.Serialization;
        public class Order { public int Id { get; set; } }
        [JsonSerializable(typeof(Order))] public partial class AppJson : JsonSerializerContext { }
        """;

    private const string Select = "new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name)";

    /// <summary>Calls on the result of a failed <c>Select</c>, one shape per method.</summary>
    private static readonly string[] OnFailed =
    [
        "$S!.ToList()",
        "($S).ToList()",
        "($S)?.ToList()",
        "($S?.ToList())?.Count",
        "$S.ToList()!.First()",
        "$S.ToArray()[0].Trim()",
        "$S?.ToArray()?[0]?.Trim()",
        "$S?.ToArray()?[0].Trim()?.Length",
        "(await Task.FromResult(AppJson.Default.Order.Type.Name)).Trim()",
        "((IEnumerable<string>)$S).ToList()",
        "(b ? $S : null).ToList()",
        "(b ? null : $S).ToList()",
        "($S ?? null).ToList()",
        "$S?.ToList().Where(x => x != null)?.ToList()?.Count",
        "($S as IEnumerable<string>)?.ToList()?.Count",
        "$S!?.ToList()!?.Count",
        "($S?.ToList()).First()",
        "($S?.ToList()?.ToList()).First()",
        "$S?.ToList()?.ToList()?.Count",
        "$S?.Skip(0)?.ToList()?[0]?.Length",
        "((b ? $S : null) ?? new string[0]).ToList()?.Count"
    ];

    private static string Source(IReadOnlyList<string> bodies) => """
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        public static class Probes
        {

        """ + string.Concat(bodies.Select((body, index) =>
        $"    static async Task<object> M{index}(bool b) => {body.Replace("$S", Select, StringComparison.Ordinal)};\n")) + "}\n";

    private static MethodsSlice Analyze(string source)
    {
        using var fixture = new TempTree("issue174");
        File.WriteAllText(Path.Combine(fixture.Root, "Repro.csproj"), Project);
        File.WriteAllText(Path.Combine(fixture.Root, "Json.cs"), Context);
        File.WriteAllText(Path.Combine(fixture.Root, "Probes.cs"), source);
        return Depscan.Dosai.GetMethodsSlice(fixture.Root);
    }

    private static List<MethodCalls> Unresolved(MethodsSlice slice) => slice.MethodCalls!
        .Where(call => call.FileName == "Probes.cs" && call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved)
        .ToList();

    [Fact]
    public void Methods_CallsOnAFailedCall_GiveNoUnresolvedRow()
    {
        var slice = Analyze(Source(OnFailed));

        Assert.Empty(Unresolved(slice).Select(call => $"{call.LineNumber}:{call.CalledMethod}"));
    }

    [Fact]
    public void Methods_CallsThroughALocal_KeepOneRowEach()
    {
        var slice = Analyze(Source(["null"]).Replace("}\n", """
                static object A16() { var q = new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name); return q.ToList(); }
                static object A17() { var q = new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name); return q?.ToList()?.Count; }
            }

            """, StringComparison.Ordinal));

        var rows = Unresolved(slice);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, call => Assert.Equal("ToList", call.CalledMethod));
        Assert.Equal(2, rows.Select(call => call.LineNumber).Distinct().Count());
    }

    [Fact]
    public void Methods_MissingCallsInConditionalChains_EachKeepTheirRow()
    {
        var slice = Analyze("""
            public static class Probes
            {
                static string S() => "x";
                static object B01(string s) => s?.MissingOne().Length;
                static object B02(string s) => s?.MissingTwo()?.Length;
                static object B03() => S()?.MissingThree()?.Length;
                static object B04(string s) => s?.MissingFour()?[0]?.Length;
                static object B05(string s) => s?.Trim()?.MissingFive()?.Length;
                static object B06(string s) => s?.Trim()?.MissingSix();
                static object B07(string s, bool b) => (b ? s : s.Trim()).MissingSeven();
                static object B08(string s) => (s?.Trim() ?? S()).MissingEight()?.Length;
                static object B09(object s) => (s as string)?.MissingNine()?.Length;
            }

            """);

        Assert.Equal(
            ["MissingOne", "MissingTwo", "MissingThree", "MissingFour", "MissingFive", "MissingSix", "MissingSeven", "MissingEight", "MissingNine"],
            Unresolved(slice).OrderBy(call => call.LineNumber).Select(call => call.CalledMethod!.Split('.')[^1]));
    }

    [Theory]
    [InlineData("($S as System.Collections.IEnumerable).Missing()")]
    [InlineData("($S as System.Collections.IEnumerable)?.Missing()")]
    [InlineData("((System.Collections.IEnumerable)$S).Missing()")]
    public void Methods_MissingCallOnAConvertedFailedCall_KeepsItsRow(string body)
    {
        // The conversion names the type of the receiver, so the failed Select is not the reason.
        var row = Assert.Single(Unresolved(Analyze(Source([body]))));

        Assert.Equal("Missing", row.CalledMethod!.Split('.')[^1]);
    }

    private static (List<UnboundCallKind> Kinds, UnboundCallMemo Memo) Classify(string expression, params string[] names)
    {
        var source = "using System.Linq;\npublic static class P { public static object M(bool b) => " + expression + "; }\n";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("Chain", [tree], FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference));
        var model = compilation.GetSemanticModel(tree);
        var memo = new UnboundCallMemo();
        var invocations = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        var kinds = names.Select(name =>
        {
            var invocation = invocations.First(candidate => candidate.Expression.ToString().EndsWith("." + name, StringComparison.Ordinal));
            return UnboundCalls.Classify(model, invocation, method => method.ToDisplayString(), lateBound: false, memo).Kind;
        }).ToList();
        return (kinds, memo);
    }

    private const string Failing = "new[] { 1 }.Where(x => Missing.Value == \"a\").Select(x => x)";

    [Theory]
    [InlineData("?.ToList()?.Count")]
    [InlineData("?.ToList()?[0]")]
    public void Classify_TwoConditionals_WalksTheInnerCallsOnly(string tail)
    {
        var (kinds, memo) = Classify(Failing + tail, "ToList");

        Assert.Equal([UnboundCallKind.OnFailedInnerCall], kinds);
        // Select and the Where under it.
        Assert.Equal(2, memo.WalkSteps);
    }

    [Fact]
    public void Classify_MissingCallBeforeAnotherConditional_VisitsNoCallTwice()
    {
        var (kinds, memo) = Classify("\"x\".Trim()?.MissingOne()?.Length", "MissingOne");

        Assert.Equal([UnboundCallKind.Missing], kinds);
        Assert.Equal(1, memo.WalkSteps);
    }

    [Fact]
    public void Classify_ConditionalArms_AreBounded()
    {
        // Every level names two arms; the walk under them stays within the step budget.
        var expression = "\"a\".Trim()";
        for (var depth = 0; depth < 200; depth++)
        {
            expression = $"(b ? {expression} : \"b\".Trim()).MissingOne()";
        }

        var (_, memo) = Classify(expression, "MissingOne");

        Assert.InRange(memo.WalkSteps, 1, 1025);
    }
}
