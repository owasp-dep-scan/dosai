using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// The source pass follows a tainted value through an exception into the catch clauses of a try:
// a throw inside the try does, and so does a call or an object creation that receives the value.
// Each method is named for whether its source must reach a sink (_YES) or must not (_NO).
public sealed class SourceExceptionFlowTests
{
    private const string CSharpSource = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Threading.Tasks;

        public static class Program
        {
            public static void Main() { }
            static void Lookup(string s) { throw new InvalidOperationException(s); }
            static bool Flag() => Environment.ProcessorCount > 2;
            static bool Run(string s) { Process.Start(s); return true; }

            static void F01_BranchOnly_NO() { var t = Console.ReadLine(); var lit = t == "on"; try { if (lit) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void F02_LoadUnrelatedCall_NO() { var t = Console.ReadLine(); string k; try { k = t!; Flag(); } catch (Exception e) { Process.Start(e.Message); } }
            static void F03_EqInTry_NO() { var t = Console.ReadLine(); try { if (t == "on") Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void F04_LengthInTry_NO() { var t = Console.ReadLine(); try { if (t!.Length > 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void F05_Throw_YES() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void F06_Parse_YES() { var t = Console.ReadLine(); try { Environment.ExitCode = int.Parse(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void F07_VoidCall_YES() { var t = Console.ReadLine(); try { Lookup(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void F08_Filter_YES() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) when (e.Message.Length > 2) { Process.Start(e.Message); } }
            static void F09_FilterRead_YES() { var t = Console.ReadLine(); try { Lookup(t!); } catch (InvalidOperationException e) when (Run(e.Message)) { } }
            static void F10_Rethrow_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception) { throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void F11_ThrowNew_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception i) { throw new Exception("x", i); } } catch (Exception e) { Process.Start(e.ToString()); } }
            static void F12_NestedReachesOuter_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } finally { Flag(); } } catch (Exception e) { Process.Start(e.Message); } }
            static void F13_CatchBodyThrows_YES() { var t = Console.ReadLine(); try { try { Flag(); } catch (Exception) { throw new Exception(t); } } catch (Exception e) { Process.Start(e.Message); } }
            static void F14_CatchBodyOwnTry_NO() { var t = Console.ReadLine(); try { Flag(); } catch (Exception e) { Process.Start(e.Message); throw new Exception(t); } }
            static void F15_Ctor_YES() { var t = Console.ReadLine(); try { var u = new Uri(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void F16_ThrowConstant_NO() { var t = Console.ReadLine(); try { throw new Exception("fixed"); } catch (Exception e) { Process.Start(e.Message); } }
            static void F17_Receiver_YES() { var t = Console.ReadLine(); try { t!.Insert(99, "x"); } catch (Exception e) { Process.Start(e.Message); } }
            static void F18_StringMembers_NO() { var t = Console.ReadLine(); try { if (t!.Equals("a") || string.IsNullOrEmpty(t) || string.IsNullOrWhiteSpace(t)) Environment.ExitCode = 1; var u = string.Concat(t, "a") + t; var v = $"b {t}"; } catch (Exception e) { Process.Start(e.Message); } }
            static void F19_LambdaBody_NO() { var t = Console.ReadLine(); try { Action a = () => throw new Exception(t); Func<int> b = () => int.Parse(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void F20_LocalFunctionBody_NO() { var t = Console.ReadLine(); try { void Local() { throw new Exception(t); } } catch (Exception e) { Process.Start(e.Message); } }
            static async Task F21_AsyncThrow_YES() { var t = Console.ReadLine(); try { await Task.Yield(); throw new Exception(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void F22_ReusedName_NO() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) { Environment.ExitCode = 1; } try { Lookup("const"); } catch (Exception e) { Process.Start(e.Message); } }
            static void F23_FilterSwallows_NO() { var t = Console.ReadLine(); try { try { Flag(); } catch (Exception) when (Run2(t!)) { } } catch (Exception e) { Process.Start(e.Message); } }
            static bool Run2(string s) => true;
            static void F24_LongChain_YES() { var t = Console.ReadLine(); try { new System.Text.StringBuilder().Append(t).Append("a").Append("b").ToString(); } catch (Exception e) { Process.Start(e.Message); } }

            static void F31_UnboundCall_YES() { var t = Console.ReadLine(); try { Missing.Load(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void F32_UnboundCreation_YES() { var t = Console.ReadLine(); try { var m = new Missing(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void F33_UnboundClean_NO() { var t = Console.ReadLine(); try { Missing.Load("a"); } catch (Exception e) { Process.Start(e.Message); } }
            static void F34_OutArgument_NO() { var t = Console.ReadLine(); var d = new System.Collections.Generic.Dictionary<string, string>(); var v = t; try { d.TryGetValue("a", out v); } catch (Exception e) { Process.Start(e.Message); } }
            static void F36_UnboundOut_NO() { var t = Console.ReadLine();
                try { Missing.Load(out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void F37_UnboundRef_YES() { var t = Console.ReadLine();
                try { Missing.Load(ref t); } catch (Exception e) { Process.Start(e.Message); } }
            static void WrapUnboundOut(string s) {
                try { Missing.Load(out s); } catch (Exception e) { Process.Start(e.Message); } }
            static void F38_SummaryUnboundOut_NO() { WrapUnboundOut(Console.ReadLine()!); }
            static void F39_UnboundOutSuppressed_NO()
            {
                var t = Console.ReadLine();
                try { Missing.Load(out t!); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F40_UnboundOutParenthesized_NO()
            {
                var t = Console.ReadLine();
                try { Missing.Load(out (t)); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F41_UnboundOutNested_NO()
            {
                var t = Console.ReadLine();
                try { new Missing(out ((t!))); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F42_UnboundRefSuppressed_YES()
            {
                var t = Console.ReadLine();
                try { Missing.Load(ref t!); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F43_UnboundValueSuppressed_YES()
            {
                var t = Console.ReadLine();
                try { Missing.Load((t!)); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void WrapSuppressedOut(string s)
            {
                try { Missing.Load(out s!); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F44_SummaryOutSuppressed_NO() { WrapSuppressedOut(Console.ReadLine()!); }
            static void WrapSuppressedRef(string s)
            {
                try { Missing.Load(ref s!); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F45_SummaryRefSuppressed_YES() { WrapSuppressedRef(Console.ReadLine()!); }
            static void F35_Dynamic_YES() { var t = Console.ReadLine(); try { dynamic d = new object(); d.Load(t); } catch (Exception e) { Process.Start(e.Message); } }

            static void Wrap(string s) { try { if (s == "a") Environment.ExitCode = 2; } catch (Exception e) { Process.Start(e.Message); } }
            static void F25_SummaryBranch_NO() { Wrap(Console.ReadLine()!); }
            static void WrapThrow(string s) { try { throw new Exception(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void F26_SummaryThrow_YES() { WrapThrow(Console.ReadLine()!); }
            static void WrapCall(string s) { try { int.Parse(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void F27_SummaryCall_YES() { WrapCall(Console.ReadLine()!); }
            static void WrapNested(string s) { try { try { throw new Exception(s); } catch (Exception) { throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void F28_SummaryNested_YES() { WrapNested(Console.ReadLine()!); }
            static void WrapLambda(string s) { try { Action a = () => throw new Exception(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void F29_SummaryLambda_NO() { WrapLambda(Console.ReadLine()!); }
            static void WrapString(string s) { try { s.Equals("a"); string.IsNullOrEmpty(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void F30_SummaryString_NO() { WrapString(Console.ReadLine()!); }
        }
        """;

    // The build both passes read: one flow of each kind of hand-over, one method each.
    private const string BuiltSource = """
        using System;
        using System.Diagnostics;

        public static class Program
        {
            public static void Main() { Thrown(); Parsed(); Wrapped(); }
            static void Thrown() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void Parsed() { var t = Console.ReadLine(); try { Environment.ExitCode = int.Parse(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void Wrap(string s) { try { throw new Exception(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void Wrapped() { Wrap(Console.ReadLine()!); }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics

        Public Module Program
            Sub Main()
            End Sub

            Function Flag() As Boolean
                Return Environment.ProcessorCount > 2
            End Function

            Sub F01_Throw_YES()
                Dim t = Console.ReadLine()
                Try
                    Throw New Exception(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F02_When_YES()
                Dim t = Console.ReadLine()
                Try
                    Throw New Exception(t)
                Catch e As Exception When Flag()
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F03_Branch_NO()
                Dim t = Console.ReadLine()
                Dim l = t = "on"
                Try
                    If l Then Environment.ExitCode = 1
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F04_ExistingLocal_YES()
                Dim t = Console.ReadLine()
                Dim e As Exception = Nothing
                Try
                    Integer.Parse(t)
                Catch e
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F05_ExistingLocalClean_NO()
                Dim t = Console.ReadLine()
                Dim e As Exception = New Exception(t)
                Try
                    Flag()
                Catch e
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F06_Rethrow_YES()
                Dim t = Console.ReadLine()
                Try
                    Try
                        Throw New Exception(t)
                    Catch e As Exception
                        Throw
                    End Try
                Catch outer As Exception
                    Process.Start(outer.Message)
                End Try
            End Sub

            Sub F07_Lambda_NO()
                Dim t = Console.ReadLine()
                Try
                    Dim a = Sub() Throw New Exception(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub Fill(<System.Runtime.InteropServices.Out> ByRef s As String)
                s = "x"
            End Sub

            Sub Check(ByRef s As String)
                Throw New Exception(s)
            End Sub

            Sub F09_OutOfFramework_NO()
                Dim t = Console.ReadLine()
                Dim d = New System.Collections.Generic.Dictionary(Of String, String)()
                Try
                    d.TryGetValue("key", t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F10_OutAttribute_NO()
                Dim t = Console.ReadLine()
                Try
                    Fill(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F11_ByRef_YES()
                Dim t = Console.ReadLine()
                Try
                    Check(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub Wrap(s As String)
                Try
                    Throw New Exception(s)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub F08_Summary_YES()
                Wrap(Console.ReadLine())
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_CSharp_ExceptionFlowsReachTheCatchClauses() => AssertNamedMethods("Program.cs", CSharpSource);

    [Fact]
    public void DataFlows_VisualBasic_ExceptionFlowsReachTheCatchClauses() => AssertNamedMethods("Program.vb", VisualBasicSource);

    [Fact]
    public void DataFlows_CatchVariable_IsReachedThroughAnAssignmentNode()
    {
        using var tree = new TempTree("exception-flow");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), CSharpSource);

        var result = DataFlowAnalyzer.Analyze(tree.Root, null);

        var edges = result.Edges.Where(edge => edge.Kind == "ExceptionAssignment").ToList();
        Assert.NotEmpty(edges);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.All(edges, edge => Assert.Equal("Assignment", nodes[edge.TargetId].Kind));
    }

    [Theory]
    [InlineData("Thrown")]
    [InlineData("Parsed")]
    [InlineData("Wrapped")]
    public void DataFlows_BuiltTree_ReportsAnExceptionFlowOnce(string method)
    {
        using var tree = new TempTree("exception-flow-built");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), BuiltSource);
        var output = Directory.CreateDirectory(Path.Combine(tree.Root, "bin", "Release", "net11.0")).FullName;
        EmitFixture.EmitApplication(Path.Combine(output, "app.dll"), "app", ("Program.cs", BuiltSource));

        var result = DataFlowAnalyzer.Analyze(tree.Root, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Single(result.Slices, slice => nodes[slice.SourceId].MethodName == method);
    }

    private static void AssertNamedMethods(string fileName, string source)
    {
        using var tree = new TempTree("exception-flow");
        File.WriteAllText(Path.Combine(tree.Root, fileName), source);

        var result = DataFlowAnalyzer.Analyze(tree.Root, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        var named = System.Text.RegularExpressions.Regex.Matches(source, @"F\d\d\w+?_(?:YES|NO)(?=\()").Select(match => match.Value).Distinct().ToList();
        Assert.Equal(named.Where(name => name.EndsWith("_YES", StringComparison.Ordinal)).Order(StringComparer.Ordinal), named.Where(reached.Contains).Order(StringComparer.Ordinal));
    }
}
