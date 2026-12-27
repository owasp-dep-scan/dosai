using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A Visual Basic lambda that returns a value has an implicit return local without a name.
public sealed class VisualBasicLambdaDataFlowTests
{
    private const string Source = """
        Imports System
        Imports System.Diagnostics
        Imports System.Linq

        Module Program
            Sub Main()
                Dim f = Function() 5
                Dim g = Function(x As Integer) If(x > 1, x, 2)
                Dim h = Function() New With {.A = 1, .B = 2}
                Dim i = Function(q As IQueryable(Of String)) From z In q Select z
                Dim j = Function(s As String)
                            Return s.Trim()
                        End Function
                Dim k = Function() Console.ReadLine()
            End Sub

            Sub F01_LambdaResult_YES()
                Dim read = Function() Console.ReadLine()
                Process.Start(read())
            End Sub

            Sub F02_CapturedValue_YES()
                Dim t = Console.ReadLine()
                Dim run = Function() Process.Start(t)
            End Sub

            Sub F03_Constant_NO()
                Dim give = Function() "ls"
                Process.Start(give())
            End Sub

            Function Factory() As Func(Of String)
                Return Function() "ls"
            End Function
        End Module
        """;

    [Fact]
    public void DataFlows_VisualBasicLambdaReturningAValue_IsAnalyzed()
    {
        using var tree = new TempTree("vb-lambda");
        File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), Source);

        var result = DataFlowAnalyzer.Analyze(tree.Root, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("F02_CapturedValue_YES", reached);
        Assert.DoesNotContain("F03_Constant_NO", reached);
        Assert.All(result.Nodes, node => Assert.NotNull(node.Name));
    }

    // A pattern that matches no named symbol must not match the nameless return local.
    [Fact]
    public void DataFlows_NamelessSymbol_MatchesNoNamePattern()
    {
        using var tree = new TempTree("vb-lambda-pattern");
        File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), Source);
        var patterns = Path.Combine(tree.Root, "patterns.json");
        File.WriteAllText(patterns, """{ "Sources": [ { "Target": "Source", "Kind": "Name", "Match": "Regex", "Pattern": "^$", "Category": "nameless" } ] }""");

        var result = DataFlowAnalyzer.Analyze(tree.Root, patterns);

        Assert.DoesNotContain(result.Nodes, node => node.Category == "nameless");
    }
}
