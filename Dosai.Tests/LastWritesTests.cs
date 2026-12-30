using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

public sealed class LastWritesTests
{
    [Fact]
    public void KeysSince_RandomWrites_GivesWhatAListOfAllWritesGives()
    {
        var random = new Random(1);
        var (writes, all) = (new LastWrites(), new List<string>());
        for (var round = 0; round < 20_000; round++)
        {
            var key = $"key{random.Next(60)}";
            writes.Add(key);
            all.Add(key);
            if (round % 50 == 0)
            {
                var count = random.Next(Math.Max(0, all.Count - 200), all.Count + 1);
                Assert.Equal(all.Skip(count).Reverse().Distinct().Reverse(), writes.KeysSince(count));
            }
        }

        Assert.Equal(all.Count, writes.Count);
        // Writes were dropped on the way, so the comparisons crossed that.
        Assert.InRange(writes.KeptCount, 1, all.Count - 1);
    }

    [Fact]
    public void KeptCount_TheSameKeysWrittenAgainAndAgain_GrowsWithTheKeysAlone()
    {
        const int keys = 500;
        var writes = new LastWrites();
        for (var round = 0; round < 1_000; round++)
        {
            for (var key = 0; key < keys; key++)
            {
                writes.Add($"key{key}");
            }
        }

        Assert.InRange(writes.KeptCount, keys, 5 * keys);
    }
}
