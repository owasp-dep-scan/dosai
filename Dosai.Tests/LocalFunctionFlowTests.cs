using Xunit;

namespace Dosai.Tests;

// Local functions share the variables of their method, and each has parameters of its own.
public sealed class LocalFunctionFlowTests
{
    private const string Members = """
        static void Case1()
        {
            var line = "";
            Fill();
            Process.Start(Read());
            void Fill() { line = Console.ReadLine(); }
            string Read() { return line; }
        }
        static void Case2()
        {
            var line = "";
            Keep("ls");
            Open(Console.ReadLine());
            void Keep(string text) { line = text; }
            void Open(string title) { title.Trim(); Process.Start(line); }
        }

        // No case calls Setup. Its local function stores its parameter in Field, and the parameter of the next local
        // function, Open, is another one.
        static string Field = "";
        static void Setup() { Keep("ls"); void Keep(string text) { Field = text; } }
        static void Case3()
        {
            Open(Console.ReadLine());
            void Open(string title) { title.Trim(); Process.Start(Field); }
        }
        """;

    private static readonly string[] WithFlow = ["Case1"];

    [Fact]
    public void Run_LocalFunctions_HasTheListedFlows() => Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_LocalFunctions_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
