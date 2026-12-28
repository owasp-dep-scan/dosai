using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A Visual Basic method hands its callers what a C# one does: the sinks its parameters and
// fields reach, the sources it returns, and its own name and parameters on the nodes in it.
public sealed class VisualBasicSummaryTests
{
    private const string Project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""";

    private const string Source = """
        Imports System
        Imports System.Diagnostics
        Public Class Runner
            Private _cmd As String
            Private ReadOnly _kept As String
            Public Property Program As String
            Private _full As String
            Public Property Full As String
                Get
                    Return _full
                End Get
                Set(value As String)
                    Process.Start(value)
                End Set
            End Property
            Public Sub New(seed As String)
                _kept = seed
            End Sub
            Public Sub New(seed As String, other As Integer)
                Process.Start(seed)
            End Sub
            Public Sub Fill(text As String)
                _cmd = text
            End Sub
            Public Sub Go()
                Process.Start(_cmd)
            End Sub
            Public Sub GoKept()
                Process.Start(_kept)
            End Sub
            Public Shared Operator +(a As Runner, b As String) As Runner
                Process.Start(b)
                Return a
            End Operator
        End Class
        Public Module Program
            Sub Start2(text As String)
                Process.Start(text)
            End Sub
            Sub Outer(text As String)
                Dim s = "x " & text
                Start2(s)
            End Sub
            Function Echo(text As String) As String
                Return text
            End Function
            Function EchoOld(text As String) As String
                EchoOld = text
            End Function
            Function Read() As String
                Return Console.ReadLine()
            End Function
            Sub Give(ByRef target As String)
                target = Console.ReadLine()
            End Sub
            Sub Ordered(label As String, item As String)
                Process.Start(item)
            End Sub
            Function Wrap(text As String) As Object
                Return Html.Raw(text)
            End Function
            Sub ThroughHelper()
                Dim a = Console.ReadLine()
                Start2(a)
            End Sub
            Sub ThroughTwoHelpers()
                Dim a = Console.ReadLine()
                Outer(a)
            End Sub
            Sub ThroughReturn()
                Dim a = Console.ReadLine()
                Process.Start(Echo(a))
            End Sub
            Sub ThroughFunctionName()
                Dim a = Console.ReadLine()
                Process.Start(EchoOld(a))
            End Sub
            Sub FromReturnedSource()
                Process.Start(Read())
            End Sub
            Sub FromByRefSource()
                Dim a = ""
                Give(a)
                Process.Start(a)
            End Sub
            Sub NamedArgument()
                Dim a = Console.ReadLine()
                Ordered(item:=a, label:="x")
            End Sub
            Sub NamedHarmlessArgument()
                Dim a = Console.ReadLine()
                Ordered(item:="ls", label:=a)
            End Sub
            Sub ThroughField()
                Dim r = New Runner("x")
                r.Fill(Console.ReadLine())
                r.Go()
            End Sub
            Sub ThroughConstructorField()
                Dim r = New Runner(Console.ReadLine())
                r.GoKept()
            End Sub
            Sub ThroughConstructor()
                Dim r = New Runner(Console.ReadLine(), 1)
            End Sub
            Sub ThroughUnresolvedCall()
                Dim a = Console.ReadLine()
                Wrap(a)
            End Sub
            Sub Main(args As String())
                Process.Start(args(0))
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_VisualBasicMethods_HandTheirFlowsToTheirCallers()
    {
        using var tree = Tree("vb-summaries", Source);

        Assert.Equal(
            [
                "FromByRefSource:Start", "FromReturnedSource:Start", "Main:Start", "NamedArgument:Ordered", "ThroughConstructor:.ctor",
                "ThroughConstructorField:GoKept", "ThroughField:Go", "ThroughFunctionName:Start", "ThroughHelper:Start2",
                "ThroughReturn:Start", "ThroughTwoHelpers:Outer", "ThroughUnresolvedCall:Wrap"
            ],
            Flows(tree).Select(flow => $"{flow.Sink.MethodName}:{flow.Sink.Name}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_VisualBasicExtensionMethods_HandTheirFlowsToTheirCallers()
    {
        const string source = """
            Imports System
            Imports System.Diagnostics
            Imports System.Runtime.CompilerServices
            Module Programs
                <Extension> Sub Launch(program As String)
                    Process.Start(program)
                End Sub
                <Extension> Sub LaunchSecond(label As String, program As String)
                    Process.Start(program)
                End Sub
                <Extension> Sub LaunchLater(program As String)
                    program.Launch()
                End Sub
                <Extension> Function Same(program As String) As String
                    Return program
                End Function
                <Extension> Sub Read(label As String, ByRef program As String)
                    program = Console.ReadLine()
                End Sub
            End Module
            Module Program
                Sub OnReceiver()
                    Dim a = Console.ReadLine()
                    a.Launch()
                End Sub
                Sub ByFullName()
                    Dim a = Console.ReadLine()
                    Programs.Launch(a)
                End Sub
                Sub AsArgument()
                    Dim a = Console.ReadLine()
                    Call "x".LaunchSecond(a)
                End Sub
                Sub HarmlessReceiver()
                    Dim a = Console.ReadLine()
                    a.LaunchSecond("ls")
                End Sub
                Sub ThroughTwo()
                    Dim a = Console.ReadLine()
                    a.LaunchLater()
                End Sub
                Sub Returned()
                    Dim a = Console.ReadLine()
                    Process.Start(a.Same())
                End Sub
                Sub WrittenBack()
                    Dim a = ""
                    Call "x".Read(a)
                    Process.Start(a)
                End Sub
            End Module
            """;
        using var tree = Tree("vb-extensions", source);

        Assert.Equal(
            [
                "AsArgument:LaunchSecond", "ByFullName:Launch", "OnReceiver:Launch", "Returned:Start",
                "ThroughTwo:LaunchLater", "WrittenBack:Start"
            ],
            Flows(tree).Select(flow => $"{flow.Sink.MethodName}:{flow.Sink.Name}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_VisualBasicNodes_NameTheirMethod()
    {
        using var tree = Tree("vb-method-ids", Source);

        var flow = Assert.Single(Flows(tree), flow => flow.Sink.MethodName == "ThroughHelper");
        Assert.Equal("Program", flow.Sink.ClassName);
        Assert.Contains("ThroughHelper", flow.Sink.Properties["methodId"], StringComparison.Ordinal);
        Assert.Contains("Start2", flow.Sink.Properties["sinkMethodId"], StringComparison.Ordinal);
    }

    [Fact]
    public void DataFlows_VisualBasicConstructorAndOperatorBodies_AreRead()
    {
        const string source = """
            Imports System
            Imports System.Diagnostics
            Public Class Holder
                Public Sub New()
                    Dim a = Console.ReadLine()
                    Process.Start(a)
                End Sub
                Shared Sub New()
                    Dim b = Console.ReadLine()
                    Process.Start(b)
                End Sub
                Public Shared Operator -(value As Holder) As Holder
                    Dim c = Console.ReadLine()
                    Process.Start(c)
                    Return value
                End Operator
            End Class
            """;
        using var tree = Tree("vb-bodies", source);

        Assert.Equal([6, 10, 14], Flows(tree).Select(flow => flow.Sink.LineNumber).Order());
    }

    [Fact]
    public void DataFlows_VisualBasicControllerAction_TaintsItsParameters()
    {
        const string source = """
            Imports System.Diagnostics
            Imports Microsoft.AspNetCore.Mvc
            <ApiController>
            <Route("api/items")>
            Public Class ItemsController
                Inherits ControllerBase
                <HttpGet("{tail}")>
                Public Function Item(tail As String) As IActionResult
                    Process.Start(tail)
                    Return Ok()
                End Function
            End Class
            """;
        using var tree = Tree("vb-action", source, Project.Replace("Microsoft.NET.Sdk\"", "Microsoft.NET.Sdk.Web\"", StringComparison.Ordinal));

        var flow = Assert.Single(Flows(tree));
        Assert.Equal(("http", 9), (flow.Slice.SourceCategory, flow.Sink.LineNumber));
    }

    [Fact]
    public void DataFlows_BuiltVisualBasicTree_ReportsEachFlowOnce()
    {
        var source = Source.Replace("Return Html.Raw(text)", "Return text", StringComparison.Ordinal);
        using var tree = Tree("vb-built", source);
        var unbuilt = Sites(tree);
        Directory.CreateDirectory(Path.Combine(tree.Root, "bin"));
        EmitFixture.EmitApplicationVisualBasic(Path.Combine(tree.Root, "bin", "App.dll"), "App", (Path.Combine(tree.Root, "Program.vb"), source));

        var built = Sites(tree);

        Assert.Equal(built.Distinct(), built);
        Assert.All(unbuilt, site => Assert.Contains(site, built));
    }

    private static TempTree Tree(string name, string source, string project = Project)
    {
        var tree = new TempTree(name);
        File.WriteAllText(Path.Combine(tree.Root, "App.vbproj"), project);
        File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), source);
        return tree;
    }

    private static List<string> Sites(TempTree tree) =>
        Flows(tree).Select(flow => $"{flow.Sink.LineNumber} {flow.Sink.Name} {flow.Slice.SinkCategory} {flow.Slice.SinkArgumentIndex}").Order(StringComparer.Ordinal).ToList();

    private static List<(DataFlowSlice Slice, DataFlowNode Sink)> Flows(TempTree tree)
    {
        var result = DataFlowAnalyzer.Analyze(tree.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices.Select(slice => (slice, nodes[slice.SinkId])).ToList();
    }
}
