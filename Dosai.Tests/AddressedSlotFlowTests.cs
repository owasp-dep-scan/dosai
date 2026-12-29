using Xunit;

namespace Dosai.Tests;

// The assembly pass, where the compiler takes the address of a local or an argument: for a ref argument, and
// to make a struct again in place.
public sealed class AddressedSlotFlowTests
{
    private const string Members = """
        static void Resize(string text)
        {
            var parts = new string[1];
            Array.Resize(ref parts, 2);
            parts[0] = text;
            Process.Start(parts[0]);
        }
        static void Case1() => Resize(Console.ReadLine());
        static void Grow(ref string[] parts) { if (parts.Length < 2) parts = new string[2]; }
        static void GrowOwn(string text)
        {
            var parts = new string[1];
            Grow(ref parts);
            parts[0] = text;
            Process.Start(parts[0]);
        }
        static void Case2() => GrowOwn(Console.ReadLine());
        """;

    // The length of what was typed is a flow for dosai, so these have no answer from the running program.
    private const string StructMembers = """
        static void Count(int? number) { Process.Start(number.ToString()); }
        static void Case1() => Count(Console.ReadLine().Length);
        static void CountAgain(int? number) { number = 5; Process.Start(number.ToString()); }
        static void Case2() => CountAgain(Console.ReadLine().Length);
        static void Date(DateTime day) { Process.Start(day.ToString()); }
        static void Case3() => Date(new DateTime(Console.ReadLine().Length, 1, 1));
        static void DateAgain(DateTime day) { day = new DateTime(2020, 1, 1); Process.Start(day.ToString()); }
        static void Case4() => DateAgain(new DateTime(Console.ReadLine().Length, 1, 1));
        static void Case5()
        {
            var day = new DateTime(Console.ReadLine().Length, 1, 1);
            Process.Start(day.ToString());
        }
        static void Case6()
        {
            var day = new DateTime(Console.ReadLine().Length, 1, 1);
            day = new DateTime(2020, 1, 1);
            Process.Start(day.ToString());
        }
        """;

    private static readonly string[] WithFlow = ["Case1", "Case2"];

    [Fact]
    public void Run_ArrayFilledAfterACallTookIt_HasTheListedFlows() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_ArrayFilledAfterACallTookIt_KeepsTheFlow(string pass) =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(Enum.Parse<FlowProgram.Pass>(pass)));

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_StructMadeAgainInPlace_HoldsNothingOfBefore(string pass) =>
        Assert.Equal(["Case1", "Case3", "Case5"],
            new FlowProgram(StructMembers).Scan(Enum.Parse<FlowProgram.Pass>(pass)));
}
