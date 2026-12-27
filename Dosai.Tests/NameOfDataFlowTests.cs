using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// `nameof`, `typeof` and `sizeof` are decided at compile time: their operand is not read, so no
// value flows out of them. Each method is named for whether its source must reach a sink.
public sealed class NameOfDataFlowTests
{
    private const string CSharpSource = """
        using System;
        using System.Diagnostics;

        public sealed class Password { }

        public static class Program
        {
            public static void Main() { }

            static void F01_Local_NO() { var t = Console.ReadLine(); Process.Start(nameof(t)); }
            static void F02_Member_NO() { var t = Console.ReadLine(); Process.Start(nameof(t.Length)); }
            static void F03_Coalesce_YES() { var t = Console.ReadLine(); Process.Start(t ?? "x"); }
            static void F04_Interpolation_NO() { var t = Console.ReadLine(); Process.Start($"a {nameof(t)}"); }
            static void F05_Assigned_NO() { var t = Console.ReadLine(); var n = nameof(t); n += nameof(t); Process.Start(n); }
            static void F06_Method_NO() { Process.Start(nameof(Console.ReadLine)); }
            static void F07_TypeOf_NO() { Process.Start(typeof(Password).Name); }
            static void F08_SizeOf_NO() { Process.Start(sizeof(int).ToString()); }
            static void F09_InterpolationValue_YES() { var t = Console.ReadLine(); Process.Start($"a {t} {nameof(t)}"); }
            static string Name() => nameof(Console.ReadLine);
            static void F10_SummaryReturn_NO() { Process.Start(Name()); }
            static void Start(string s) { Process.Start(nameof(s)); }
            static void F11_SummarySink_NO() { Start(Console.ReadLine()!); }
            static string Same(string s) => s;
            static void F12_SummaryValue_YES() { Process.Start(Same(Console.ReadLine()!)); }
            static object? Request;
            static void F14_InterpolatedCodePattern_NO() { Process.Start($"x {nameof(Request.QueryString)}"); }
            static void F13_InTry_NO() { var t = Console.ReadLine(); try { int.Parse(nameof(t)); } catch (Exception e) { Process.Start(e.Message); } }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics

        Public Module Program
            Sub Main()
            End Sub

            Sub F01_Local_NO()
                Dim t = Console.ReadLine()
                Process.Start(NameOf(t))
            End Sub

            Sub F02_Interpolation_NO()
                Dim t = Console.ReadLine()
                Process.Start($"a {NameOf(t)}")
            End Sub

            Sub F03_Value_YES()
                Dim t = Console.ReadLine()
                Process.Start(t)
            End Sub

            Sub F04_GetType_NO()
                Process.Start(GetType(String).Name)
            End Sub

            Function Name() As String
                Return NameOf(Console.ReadLine)
            End Function

            Sub F05_SummaryReturn_NO()
                Process.Start(Name())
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_CSharp_CompileTimeOperandsCarryNoValue() => AssertNamedMethods("Program.cs", CSharpSource);

    [Fact]
    public void DataFlows_VisualBasic_CompileTimeOperandsCarryNoValue() => AssertNamedMethods("Program.vb", VisualBasicSource);

    private static void AssertNamedMethods(string fileName, string source)
    {
        using var tree = new TempTree("nameof-flow");
        File.WriteAllText(Path.Combine(tree.Root, fileName), source);

        var result = DataFlowAnalyzer.Analyze(tree.Root, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        var named = System.Text.RegularExpressions.Regex.Matches(source, @"F\d\d\w+?_(?:YES|NO)(?=\()").Select(match => match.Value).Distinct().ToList();
        Assert.Equal(named.Where(name => name.EndsWith("_YES", StringComparison.Ordinal)).Order(StringComparer.Ordinal), named.Where(reached.Contains).Order(StringComparer.Ordinal));
    }
}
