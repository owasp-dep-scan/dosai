using Xunit;

namespace Dosai.Tests;

// Random methods that reassign their parameters, pass them on by value and by reference, store them in
// fields and swap them, in branches, loops and handlers. The seeds are fixed, so a run repeats.
public sealed class GeneratedFlowTests
{
    private const int CasesPerProgram = 250;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DataFlows_GeneratedMethods_ReportsEveryFlowOfTheRunningProgram(int seed) => Check(seed);

    // DOSAI_FLOW_SEEDS=5-60 checks more programs than a CI run has time for.
    [SkippableFact]
    public void DataFlows_MoreGeneratedMethods_ReportsEveryFlowOfTheRunningProgram()
    {
        var seeds = Environment.GetEnvironmentVariable("DOSAI_FLOW_SEEDS");
        Skip.If(string.IsNullOrWhiteSpace(seeds), "DOSAI_FLOW_SEEDS is not set.");
        var bounds = seeds!.Split('-').Select(int.Parse).ToArray();

        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.For(bounds[0], bounds[^1] + 1, new ParallelOptions { MaxDegreeOfParallelism = 4 }, seed =>
        {
            if (Record.Exception(() => Check(seed)) is { } failure) failures.Add($"Seed {seed}: {failure.Message}");
        });
        Assert.True(failures.IsEmpty, string.Join('\n', failures));
    }

    private static void Check(int seed)
    {
        var program = new FlowProgram(new FlowProgramGenerator(seed).Members(CasesPerProgram));
        var flows = program.Run();
        Assert.InRange(flows.Length, CasesPerProgram / 8, CasesPerProgram / 2);

        foreach (var pass in Enum.GetValues<FlowProgram.Pass>())
        {
            var reported = program.Scan(pass);
            Assert.True(reported.Length < CasesPerProgram / 2, $"{pass} reports {reported.Length} cases.");
            Assert.True(flows.All(reported.Contains), $"{pass} misses {string.Join(' ', flows.Except(reported))}.");
        }
    }
}
