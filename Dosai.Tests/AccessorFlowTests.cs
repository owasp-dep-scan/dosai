using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// Values that go through property accessors which only use other accessors.
public sealed class AccessorFlowTests
{
    private const string Members = """
        static string Field = "";

        static string Inner { get => Field; set => Field = value; }
        static string Middle { get => Inner; set => Inner = value; }
        static string Outer { get { return Middle; } set { Middle = value; } }
        static void Case1() { Outer = Console.ReadLine(); Process.Start(Field); }
        static void Case2() { Field = Console.ReadLine(); Process.Start(Outer); }
        static void Case3() { Outer = Console.ReadLine(); Process.Start(Outer); }
        static void Case4() { Outer = Console.ReadLine(); Field = ""; Process.Start(Outer); }

        static string Runs { set => Process.Start(value); }
        static string PassesOn { set => Runs = value; }
        static void Case5() => PassesOn = Console.ReadLine();
        static void Case6() { var t = Console.ReadLine(); PassesOn = "ls"; }

        sealed class Command
        {
            public string Text = "";
            private string Result { get { Process.Start(Text); return ""; } }
            public string Outcome => Result;
        }
        static void Case7() { var command = new Command { Text = Console.ReadLine() }; var t = command.Outcome; }

        static string Typed => Console.ReadLine();
        static string AlsoTyped => Typed;
        static void Case8() => Process.Start(AlsoTyped);

        sealed class Box
        {
            private string kept = "", other = "";
            private string Kept { get => kept; set => kept = value; }
            public string Text { get => Kept; set => Kept = value; }
            public string Other { get => other; set => other = value; }
            public void Run() => Process.Start(Text);
        }
        static void Case9() { var box = new Box(); box.Text = Console.ReadLine(); Process.Start(box.Text); }
        static void Case10() { var box = new Box(); box.Text = Console.ReadLine(); box.Run(); }
        static void Case11() { var box = new Box(); box.Other = Console.ReadLine(); box.Run(); }
        static void Case12() { var box = new Box { Text = Console.ReadLine() }; box.Run(); }
        static void Case13() { Box box = new Box(), two = new Box(); box.Text = Console.ReadLine(); two.Run(); }
        """;

    private static readonly int[] WithFlow = [1, 2, 3, 5, 7, 8, 9, 10, 12];

    // In source, a property without a field of its own is a second name for the field its accessors use, so an
    // assignment to the field leaves what the property was given.
    private static readonly int[] OverReportedInSource = [4];

    private static string[] Names(IEnumerable<int> cases) =>
        [.. cases.Select(number => $"Case{number}").Order(StringComparer.Ordinal)];

    [Fact]
    public void Run_Accessors_HasTheListedFlows() => Assert.Equal(Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_AccessorsInAssembly_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Release));

    [Fact]
    public void DataFlows_AccessorsInSource_FollowsEachAccessor() =>
        Assert.Equal(Names([.. WithFlow, .. OverReportedInSource]),
            new FlowProgram(Members).Scan(FlowProgram.Pass.Source));

    private static string[] SinksReached(string accessors, string calls)
    {
        using var tree = new TempTree("setter-sinks");
        File.WriteAllText(Path.Combine(tree.Root, "Cases.cs"), $$"""
            using System;
            using System.Diagnostics;
            sealed class Runner
            {
                private string kept = "";
                public Action Later = () => { };
                public string Text { {{accessors}} }
            }
            static class Cases
            {
                static void Run() { var runner = new Runner(); {{calls}} }
            }
            """);

        return [.. DataFlowAnalyzer.Analyze(tree.Root).Slices.Select(slice => slice.SinkCategory!).Order()];
    }

    [Theory]
    [InlineData("get => kept; set { kept = value; Process.Start(kept); }", "command")]
    [InlineData("get => kept; set { kept = value; Later = () => Process.Start(Text); }", "command")]
    [InlineData("get => kept; set { Console.WriteLine(value); kept = value; Process.Start(Text); }", "command", "log")]
    public void DataFlows_ValueThatASetterKeeps_ReachesEachOfItsSinksOnce(string accessors, params string[] sinks) =>
        Assert.Equal(sinks, SinksReached(accessors, "runner.Text = Console.ReadLine();"));

    // The property keeps the value in a field of its own, which the constant cleans. In source, a field declared
    // beside the property would still hold the input, and the function that the setter stores would report it.
    [Fact]
    public void DataFlows_ConstantAssignedAfterTheValue_AddsNoFlowOfItsOwn() =>
        Assert.Equal(["command"], SinksReached(
            "get; set { field = value; Process.Start(value); Later = () => Process.Start(Text); }",
            """runner.Text = Console.ReadLine(); runner.Text = "ls";"""));
}
