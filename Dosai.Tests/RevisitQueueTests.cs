using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// The queue that brings a method back when something it read has changed.
public sealed class RevisitQueueTests
{
    private static RevisitQueue<string> Visited(int methods, string fact)
    {
        var queue = new RevisitQueue<string>("Test pass", maxWork: 1_000);
        for (var method = 0; method < methods; method++)
        {
            queue.Begin(method);
            queue.Read(fact);
            queue.End(work: 0);
        }

        return queue;
    }

    [Fact]
    public void Changed_BringsBackTheReadersInOrder_Once()
    {
        var queue = Visited(3, "read");
        queue.Changed("read");
        queue.Changed("read");
        queue.Changed("unread");

        var visits = new List<int>();
        while (queue.TryBeginNext(out var method)) visits.Add(method);

        Assert.Equal([0, 1, 2], visits);
        Assert.Null(queue.Diagnostic);
    }

    [Fact]
    public void Read_OutsideAVisit_IsNobodys()
    {
        var queue = Visited(1, "read");
        queue.Read("later");
        queue.Changed("later");

        Assert.False(queue.TryBeginNext(out _));
    }

    [Fact]
    public void TryVisit_HalfOfABody_CountsAsHalfAVisit()
    {
        var limit = new RevisitLimit(maxWork: 0);
        var halves = 0;
        while (limit.TryVisit(share: 0.5))
        {
            halves++;
        }

        Assert.Equal(2 * RevisitLimit.MinVisits, halves);
    }

    [Theory]
    [InlineData(20, 50)]
    [InlineData(5_000, RevisitLimit.MinVisits)]
    public void TryBeginNext_MethodThatKeepsChanging_StopsWhenItsWorkIsSpent(int work, int allVisits)
    {
        var queue = new RevisitQueue<string>("Test pass", maxWork: 1_000);
        queue.Begin(0);
        queue.Read("read");
        queue.End(work);
        queue.Changed("read");
        var visits = 1;
        while (queue.TryBeginNext(out _))
        {
            visits++;
            queue.Changed("read");
            queue.End(work);
        }

        Assert.Equal(allVisits, visits);
        Assert.Equal("Test pass: 1 method(s) still changed when the limit on repeated visits was reached; " +
                     "flows through them may be missing.", queue.Diagnostic);
    }
}
