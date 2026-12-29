using Xunit;

namespace Dosai.Tests;

// A constructor's parameter goes where that constructor puts it, another constructor of the type or of its base
// included.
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
        """;

    private static readonly string[] WithFlow = ["Case2", "Case3"];

    [Fact]
    public void Run_Constructors_HasTheListedFlows() => Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Source))]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_Constructors_ReportsTheFlowsOfTheRunningProgram(string pass) =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(Enum.Parse<FlowProgram.Pass>(pass)));
}
