using Depscan.Infrastructure;
using Depscan.Tests;
using Xunit;

namespace Dosai.Tests;

// The process has one heartbeat timer, which keeps the interval it was started with and names the
// innermost open phase. A phase that another test opens at the same time could own both, so this
// test runs in the collection that nothing runs beside.
[Collection(WallClockCollection.Name)]
public sealed class DebugLogHeartbeatTests
{
    [Fact]
    public void Heartbeat_FiresWhileAPhaseRunsAndStopsAfterDisposal()
    {
        var previousInterval = DebugLog.HeartbeatInterval;
        var recorder = new DosaiTests.LineRecorder();
        try
        {
            DebugLog.HeartbeatInterval = TimeSpan.FromMilliseconds(50);
            lock (DosaiTests.ConsoleOutputLock)
            {
                var originalError = Console.Error;
                try
                {
                    Console.SetError(recorder);
                    DebugLog.Configure(true);
                    using (var phase = DebugLog.Phase("slow-phase"))
                    {
                        // The phase outlives the injected interval, so the heartbeat must fire.
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                        while (DateTime.UtcNow < deadline && recorder.Snapshot().All(line => !line.Contains("still in slow-phase", StringComparison.Ordinal)))
                        {
                            Thread.Sleep(20);
                        }

                        Assert.Contains(recorder.Snapshot(), line => DosaiTests.DebugLinePrefix.IsMatch(line) && line.Contains("still in slow-phase", StringComparison.Ordinal) && line.Contains("managed heap ", StringComparison.Ordinal));
                    }

                    // Disposal stops the heartbeat: no further slow-phase lines after the timer
                    // is gone.
                    var settled = recorder.Snapshot().Count(line => line.Contains("still in slow-phase", StringComparison.Ordinal));
                    Thread.Sleep(250);
                    Assert.Equal(settled, recorder.Snapshot().Count(line => line.Contains("still in slow-phase", StringComparison.Ordinal)));
                    DebugLog.Configure(false);
                }
                finally
                {
                    Console.SetError(originalError);
                }
            }
        }
        finally
        {
            DebugLog.Configure(false);
            DebugLog.HeartbeatInterval = previousInterval;
        }
    }
}
