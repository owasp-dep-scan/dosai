using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// The Visual Basic forms of BranchFlowTests, AccessorFlowTests and ReusedObjectFlowTests.
public sealed class VisualBasicBranchFlowTests
{
    private const string Cases = """
        Sub InOneBranch()
            Dim t = Console.ReadLine()
            If String.IsNullOrEmpty(t) Then t = "ls"
            Process.Start(t)
        End Sub
        Sub InAllBranches_Clean()
            Dim t = Console.ReadLine()
            If Flag() Then t = "ls" Else t = "ps"
            Process.Start(t)
        End Sub
        Sub ExitsFirst_Clean()
            Dim t = ""
            If Flag() Then
                t = Console.ReadLine()
                Exit Sub
            End If
            Process.Start(t)
        End Sub
        Sub NextRound()
            Dim a = "", b = ""
            While Flag()
                Process.Start(a)
                a = b
                b = Console.ReadLine()
            End While
        End Sub
        Sub UntilNextRound()
            Dim a = ""
            Do
                Process.Start(a)
                a = Console.ReadLine()
            Loop Until Flag()
        End Sub
        Sub ForNextRound()
            Dim a = ""
            For i = 1 To 3
                Process.Start(a)
                a = Console.ReadLine()
            Next
        End Sub
        Sub KeptByTheLoopLocal()
            For i = 1 To 3
                Dim a As String
                Process.Start(a)
                a = Console.ReadLine()
            Next
        End Sub
        Sub ExitLoop_Clean()
            Dim a = ""
            Do While True
                a = ""
                If Flag() Then Exit Do
                a = Console.ReadLine()
            Loop
            Process.Start(a)
        End Sub
        Sub SelectCase()
            Dim a = Console.ReadLine()
            Select Case a.Length
                Case 0
                    a = "ls"
                Case 1
                    a = "ps"
            End Select
            Process.Start(a)
        End Sub
        Sub SelectCaseElse_Clean()
            Dim a = Console.ReadLine()
            Select Case a.Length
                Case 0
                    a = "ls"
                Case Else
                    a = "ps"
            End Select
            Process.Start(a)
        End Sub
        Sub OnErrorHandler()
            Dim a = ""
            On Error GoTo Failed
            a = Console.ReadLine()
            Throw New Exception()
            Exit Sub
        Failed:
            Process.Start(a)
        End Sub
        Sub GoBack()
            Dim a = ""
        Again:
            Process.Start(a)
            a = Console.ReadLine()
            If Flag() Then GoTo Again
        End Sub
        Sub ShortCircuit()
            Dim a = Console.ReadLine()
            Dim ok = Flag() AndAlso Clean(a)
            Process.Start(a)
        End Sub

        Sub ExitTry()
            Dim a = ""
            Try
                Flag()
            Catch ex As Exception
                a = Console.ReadLine()
                Exit Try
            End Try
            Process.Start(a)
        End Sub
        Sub ExitTryThroughFinally()
            Dim a = ""
            Try
                a = Console.ReadLine()
                If Flag() Then Exit Try
                a = ""
            Finally
                Flag()
            End Try
            Process.Start(a)
        End Sub
        Sub ExitTryThenReturn_Clean()
            Dim a = Console.ReadLine()
            Try
                Exit Try
            Catch ex As Exception
                Return
            End Try
            If Flag() Then
                a = ""
            Else
                Return
            End If
            Process.Start(a)
        End Sub
        Sub OnErrorInABranchThatExits()
            Dim a = ""
            On Error GoTo Failed
            If Flag() Then
                a = Console.ReadLine()
                Flag()
                a = ""
                Exit Sub
            End If
            Exit Sub
        Failed:
            Process.Start(a)
        End Sub
        Sub OnErrorResumeNext()
            Dim a = ""
            On Error Resume Next
            If Flag() Then
                a = Console.ReadLine()
                Throw New Exception()
            End If
            Process.Start(a)
        End Sub
        Sub EachElement_Clean()
            For Each x As String In New String() {"a", "b"}
                Process.Start(x)
                x = Console.ReadLine()
            Next
        End Sub
        Sub GoToInTry()
            Dim a = ""
            Try
                If Flag() Then
                    a = Console.ReadLine()
                    GoTo Run
                End If
                Return
        Run:
                Process.Start(a)
            Finally
                a = ""
            End Try
        End Sub
        Function Read(ByRef text As String) As Boolean
            text = Console.ReadLine()
            Return Flag()
        End Function
        Sub CatchWhenRefuses()
            Dim a = ""
            Try
                Throw New Exception()
            Catch ex As Exception When Read(a)
            Catch ex As Exception
                Process.Start(a)
            End Try
        End Sub

        Property Inner As String
            Get
                Return Field
            End Get
            Set(value As String)
                Field = value
            End Set
        End Property
        Property Outer As String
            Get
                Return Inner
            End Get
            Set(value As String)
                Inner = value
            End Set
        End Property
        Sub Accessors()
            Outer = Console.ReadLine()
            Process.Start(Outer)
        End Sub
        Class Row
            Public Name As String = "ls"
            Public Title As String = "ls"
            Public Sub Ask()
                Title = Console.ReadLine()
            End Sub
        End Class
        Sub TwoLoops()
            Dim rows = {New Row(), New Row()}
            For Each row In rows
                row.Name = Console.ReadLine()
            Next
            For Each row In rows
                Process.Start(row.Name)
            Next
        End Sub
        Sub NextRow_Clean()
            For Each row In {New Row(), New Row()}
                Process.Start(row.Name)
                row.Name = Console.ReadLine()
            Next
        End Sub
        Sub RowAfterACleanOne()
            Dim rows = {New Row(), New Row()}
            For Each asked In rows
                asked.Ask()
            Next
            Dim row = New Row()
            row.Title = "ls"
            For Each row In rows
                Process.Start(row.Title)
            Next
        End Sub
        """;

    [Fact]
    public void DataFlows_VisualBasicBranches_FollowsEachPath()
    {
        using var tree = new TempTree("visual-basic-branches");
        File.WriteAllText(Path.Combine(tree.Root, "Cases.vb"), $"""
            Imports System
            Imports System.Diagnostics
            Module Cases
                Private Field As String = ""
                Function Flag() As Boolean
                    Return Environment.TickCount Mod 2 = 0
                End Function
                Function Clean(ByRef text As String) As Boolean
                    text = "ls"
                    Return True
                End Function
            {Cases}
            End Module
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var expected = Cases.Split('\n').Select(line => line.Trim())
            .Where(line => line.StartsWith("Sub ", StringComparison.Ordinal))
            .Select(line => line[4..^2]).Where(name => !name.EndsWith("_Clean", StringComparison.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), result.Slices
            .Select(slice => nodes[slice.SinkId].MethodName!).Distinct().Order(StringComparer.Ordinal));
    }
}
