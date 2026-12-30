using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// A probe against "a master that accepts the child and fails each time is not asked at the shortest pause for good"
// (docs/design/milestone-1-engine-contract.md, "Coming back"), with a master that nobody writes to, so that the child has
// caught up as soon as it is accepted.
public sealed class AcceptedAndLostProbes(ITestOutputHelper output)
{
    [Fact]
    public async Task A_child_that_is_accepted_and_lost_each_time_pauses_between_its_attempts()
    {
        // The clock of the pauses stands still: every attempt after the first comes without a pause.
        await using var nodes = await PausedNodes.OpenAsync(1_000, 30_000);
        var cuts = new ConcurrentQueue<Task>();
        nodes.Link.FromMaster = (pass, frame) =>
        {
            if (pass.Number > 1 && frame.Kind == FrameKindEnum.LoadEnd)
            {
                cuts.Enqueue(CutAsync(pass));
            }

            return ValueTask.FromResult<WireFrame?>(frame);
        };

        nodes.Link.Cut();
        await Task.Delay(TimeSpan.FromSeconds(2));
        await Task.WhenAll(cuts).WaitAsync(Bound);
        output.WriteLine($"{nodes.Link.Attempts} attempts in two seconds.");
        Assert.InRange(nodes.Link.Attempts, 2, 4);
    }

    private static async Task CutAsync(LinkPass pass)
    {
        await Task.Delay(1);
        pass.Cut();
    }
}
