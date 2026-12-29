using Xunit;

namespace Dosai.Tests;

// The assembly pass, where the compiler takes the address of a local for a ref argument.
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

    private static readonly string[] WithFlow = ["Case1", "Case2"];

    [Fact]
    public void Run_ArrayFilledAfterACallTookIt_HasTheListedFlows() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_ArrayFilledAfterACallTookIt_KeepsTheFlow(string pass) =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(Enum.Parse<FlowProgram.Pass>(pass)));
}
