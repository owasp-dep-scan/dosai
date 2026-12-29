using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

public sealed class LoopFlowTests
{
    private const string Members = """
        static void Reuse(string text)
        {
            var command = "ls";
            Process.Start(command);
            command = text;
            for (var turn = 0; turn < 2; turn++) command += turn;
        }
        static void Case1() => Reuse(Console.ReadLine());
        static void NextTurn(string text)
        {
            var command = "ls";
            for (var turn = 0; turn < 2; turn++) { Process.Start(command); command = text; }
        }
        static void Case2() => NextTurn(Console.ReadLine());
        static void NextOuterTurn(string text)
        {
            string command = "ls", next = "ls";
            while (Flag())
            {
                foreach (var part in new[] { 1, 2 }) { Process.Start(command); command = next; }
                next = text;
            }
        }
        static void Case3() => NextOuterTurn(Console.ReadLine());
        static void Later(string text)
        {
            var command = "ls";
            Action start = () => Process.Start(command);
            command = text;
            start();
        }
        static void Case4() => Later(Console.ReadLine());
        static void InnerLoopGives(string text)
        {
            var command = "ls";
            while (Flag())
            {
                Process.Start(command);
                for (var turn = 0; turn < 2; turn++) { command.Trim(); command = text; }
            }
        }
        static void Case5() => InnerLoopGives(Console.ReadLine());
        static void NextItem(string text)
        {
            var command = "ls";
            foreach (var part in new[] { 1, 2 }) { Process.Start(command); command = text; }
        }
        static void Case6() => NextItem(Console.ReadLine());
        """;

    private static readonly string[] WithFlow = ["Case2", "Case3", "Case4", "Case5", "Case6"];

    [Fact]
    public void Run_Loops_HasTheListedFlows() => Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_LoopsInSource_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(FlowProgram.Pass.Source));

    [Fact]
    public void DataFlows_VisualBasicForLoop_FollowsAValueIntoTheNextTurn()
    {
        using var tree = new TempTree("visual-basic-loop");
        File.WriteAllText(Path.Combine(tree.Root, "Report.vb"), """
            Imports System
            Imports System.Diagnostics
            Module Report
                Sub Main()
                    Repeat(Console.ReadLine())
                End Sub
                Sub Repeat(text As String)
                    Dim tool = "ls"
                    For turn = 1 To 2
                        Process.Start(tool)
                        tool = text
                    Next
                End Sub
            End Module
            """);

        Assert.Equal("command", Assert.Single(DataFlowAnalyzer.Analyze(tree.Root).Slices).SinkCategory);
    }

    // About 25,000 characters. RevisitLimit lets a method that long be visited ten times (MinVisits), and the tests
    // below hand a value on through twelve variables or loops.
    private static readonly string LongPart = string.Join("\n", Enumerable.Range(0, 400)
        .Select(number => $"note = mark + \"step {number} of the report, for the log at the end\";"));

    // The loop hands a value through twelve variables, one a turn, each through a local that it declares: a
    // declaration with a value is run again like an assignment.
    private static DataFlowResult AnalyzeHandOverLoop(string beforeTheLoop, string inTheLoop)
    {
        var names = Enumerable.Range(0, 12).Select(number => $"line{number}").ToArray();
        var moves = names.Reverse().Zip(names.Reverse().Skip(1),
            (to, from) => $"var before_{to} = {from}; {to} = before_{to}; ");
        using var tree = new TempTree("long-method");
        File.WriteAllText(Path.Combine(tree.Root, "Report.cs"), $$"""
            using System;
            static class Report
            {
                static void Main() => Write(Console.ReadLine());
                static void Write(string text)
                {
                    string note = "", mark = "* ", {{string.Join(", ", names.Select(name => $"{name} = \"\""))}};
                    Start(text);
                    {{beforeTheLoop}}
                    for (var turn = 0; turn < 3; turn++)
                    {
                        {{inTheLoop}}
                        {{string.Concat(moves)}}
                        {{names[0]}} = text;
                    }
                }
                static void Start(string text) => Begin(text);
                static void Begin(string text) => System.Diagnostics.Process.Start(text);
            }
            """);
        return DataFlowAnalyzer.Analyze(tree.Root);
    }

    [Fact]
    public void DataFlows_ShortLoopInALongMethod_StaysWithinTheLimit()
    {
        var result = AnalyzeHandOverLoop(beforeTheLoop: LongPart + LongPart + LongPart, inTheLoop: "");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("limit on repeated visits"));
        Assert.Equal("command", Assert.Single(result.Slices).SinkCategory);
    }

    [Fact]
    public void DataFlows_ValueHandedOnInALongLoop_StaysWithinTheLimit()
    {
        var result = AnalyzeHandOverLoop(beforeTheLoop: "", inTheLoop: LongPart);

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("limit on repeated visits"));
        Assert.Equal("command", Assert.Single(result.Slices).SinkCategory);
    }

    [Fact]
    public void DataFlows_ValueHandedOnInALongTopLevelLoop_ReachesTheFieldAssignedBelow()
    {
        var names = Enumerable.Range(0, 12).Select(number => $"line{number}").ToArray();
        var moves = names.Reverse().Zip(names.Reverse().Skip(1), (to, from) => $"{to} = {from}; ");
        using var tree = new TempTree("long-top-level-loop");
        File.WriteAllText(Path.Combine(tree.Root, "Report.cs"), $$"""
            using System;
            string note = "", mark = "* ", {{string.Join(", ", names.Select(name => $"{name} = \"\""))}};
            for (var turn = 0; turn < 16; turn++)
            {
                {{LongPart}}
                {{string.Concat(moves)}}
                line0 = Console.ReadLine();
            }
            Tool.Name = line11;
            Tool.Start();
            static class Tool
            {
                public static string Name = "ls";
                public static void Start() => System.Diagnostics.Process.Start(Name);
            }
            """);

        Assert.Equal("command", Assert.Single(DataFlowAnalyzer.Analyze(tree.Root).Slices).SinkCategory);
    }

    // The innermost loop assigns what the outermost reads.
    [Fact]
    public void DataFlows_TwelveLoopsInsideOneAnother_StayWithinTheLimit()
    {
        var names = Enumerable.Range(0, 13).Select(number => $"line{number}").ToArray();
        var loops = names.Zip(names.Skip(1),
            (from, to) => $"for (var at_{to} = 0; at_{to} < 2; at_{to}++) {{ {to} = {from};\n");
        using var tree = new TempTree("loops-inside-loops");
        File.WriteAllText(Path.Combine(tree.Root, "Report.cs"), $$"""
            using System;
            static class Report
            {
                static void Main() => Write(Console.ReadLine());
                static void Write(string text)
                {
                    string note = "", mark = "* ", {{string.Join(", ", names.Select(name => $"{name} = \"\""))}};
                    {{string.Concat(loops)}}
                        line0 = text;
                        {{LongPart}}
                    {{new string('}', names.Length - 1)}}
                    Start(line12);
                }
                static void Start(string text) => Begin(text);
                static void Begin(string text) => System.Diagnostics.Process.Start(text);
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("limit on repeated visits"));
        Assert.Equal("command", Assert.Single(result.Slices).SinkCategory);
    }

    // Every turn brings each line one more of the parts.
    [Fact]
    public void DataFlows_LoopThatGathersTwoHundredParameters_IsLeftAtTheLimit()
    {
        var numbers = Enumerable.Range(1, 200).Reverse().ToArray();
        using var tree = new TempTree("gathering-loop");
        File.WriteAllText(Path.Combine(tree.Root, "Report.cs"), $$"""
            static class Report
            {
                static void Write({{string.Join(", ", numbers.Select(number => $"string part{number}"))}})
                {
                    string line0 = "", {{string.Join(", ", numbers.Select(number => $"line{number} = \"\""))}};
                    for (var turn = 0; turn < 3; turn++)
                    {
                        {{string.Concat(numbers.Select(number => $"line{number} = line{number - 1} + part{number}; "))}}
                    }
                }
            }
            """);

        Assert.Single(DataFlowAnalyzer.Analyze(tree.Root).Diagnostics,
            diagnostic => diagnostic.Contains("limit on repeated visits"));
    }
}
