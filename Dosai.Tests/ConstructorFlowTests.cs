using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A constructor's parameter goes where that constructor puts it, another constructor of the type or of its base
// included. A primary constructor's parameter is a member that the methods of the type assign and read.
public sealed class ConstructorFlowTests
{
    private const string Members = """
        class Opener
        {
            string tool = "ls", label = "";
            public Opener(string tool) { this.tool = tool; }
            public Opener(string label, int size) { this.label = label; Process.Start(this.tool); }
        }
        static void Case1() => new Opener(Console.ReadLine(), 1);

        class Starter { public Starter(string text) { Process.Start(text); } }
        class Derived : Starter { public Derived(string text) : base(text) { } }
        static void Case2() => new Derived(Console.ReadLine());
        class Shorter
        {
            public Shorter(string text) : this(text, 1) { }
            Shorter(string text, int size) { Process.Start(text); }
        }
        static void Case3() => new Shorter(Console.ReadLine());
        class Fixed : Starter { public Fixed(string text) : base("ls") { } }
        static void Case4() => new Fixed(Console.ReadLine());

        class Runner(string tool, string note)
        {
            public void Use(string text) { tool = text; }
            public void Note(string text) { note = text; }
            public void Run() { Process.Start(tool); }
            public void Case7() { tool = Console.ReadLine(); Process.Start(tool); }
            public void Case8() { tool = Console.ReadLine(); tool = "ls"; Process.Start(tool); }
            public void Case9() { Use(Console.ReadLine()); Process.Start(tool); }
        }
        static void Case5() { var runner = new Runner("ls", ""); runner.Use(Console.ReadLine()); runner.Run(); }
        static void Case6() { var runner = new Runner("ls", ""); runner.Note(Console.ReadLine()); runner.Run(); }
        static void Case7() => new Runner("ls", "").Case7();
        static void Case8() => new Runner("ls", "").Case8();
        static void Case9() => new Runner("ls", "").Case9();
        """;

    private static readonly string[] WithFlow = ["Case2", "Case3", "Case5", "Case7", "Case9"];

    [Fact]
    public void Run_Constructors_HasTheListedFlows() => Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Source))]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_Constructors_ReportsTheFlowsOfTheRunningProgram(string pass) =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(Enum.Parse<FlowProgram.Pass>(pass)));

    private const string WrittenByReference = """
        class Reader(string tool)
        {
            static bool Read(out string text) { text = Console.ReadLine(); return true; }
            static void Copy(string from, ref string to) { to = from; }
            void Take() { Read(out tool); }
            public void Case1() { tool = "ls"; if (Read(out tool)) Process.Start(tool); }
            public void Case2(string text) { tool = "ls"; Copy(text, ref tool); Process.Start(tool); }
            public void Case3() { Take(); Process.Start(tool); }
            public void Case4() { Read(out tool); tool = "ls"; Process.Start(tool); }
        }
        static void Case1() => new Reader("ls").Case1();
        static void Case2() => new Reader("ls").Case2(Console.ReadLine());
        static void Case3() => new Reader("ls").Case3();
        static void Case4() => new Reader("ls").Case4();
        """;

    private static readonly string[] WrittenWithFlow = ["Case1", "Case2", "Case3"];

    [Fact]
    public void Run_ConstructorParameterWrittenByReference_HasTheListedFlows() =>
        Assert.Equal(WrittenWithFlow, new FlowProgram(WrittenByReference).Run());

    [Fact]
    public void DataFlows_ConstructorParameterWrittenByReference_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(WrittenWithFlow, new FlowProgram(WrittenByReference).Scan(FlowProgram.Pass.Source));

    [Fact]
    public void DataFlows_ConstructorParameterWrittenOverByReference_ReportsWhatWasWritten()
    {
        using var tree = new TempTree("written-over-parameter");
        File.WriteAllText(Path.Combine(tree.Root, "Reader.cs"), """
            using System;
            using System.Diagnostics;
            class Reader(string tool)
            {
                static void Copy(string from, ref string to) { to = from; }
                void Run()
                {
                    tool = Console.ReadLine();
                    Copy(Console.In.ReadToEnd(), ref tool);
                    Process.Start(tool);
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Equal(["In"], result.Slices.Select(slice => nodes[slice.SourceId].Name));
    }
}
