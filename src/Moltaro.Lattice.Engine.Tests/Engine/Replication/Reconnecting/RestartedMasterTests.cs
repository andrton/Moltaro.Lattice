using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A durable master that was closed and opened again keeps nothing for the children it had: one that stands exactly at its
// sequence goes on, and every other one needs a load.
public sealed class RestartedMasterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_of_a_durable_master_that_was_opened_again_goes_on_when_it_lacks_nothing_and_needs_a_load_otherwise(bool lacksNothing)
    {
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var master = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Eventually.AtAsync(child, (await InsertAsync(master, 2)).Position);
        link.Refusing = true;
        if (!lacksNothing)
        {
            link.Cut(refusing: true);
            await InsertAsync(master, 3);
        }

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await link.AttemptAsync(4);
        await AwayAsync(child, lacksNothing ? LatticeStatusReasonEnum.MasterClosed : LatticeStatusReasonEnum.ConnectionLost);

        await using var again = await FailoverNodes.OpenMasterAsync(store);
        link.LeadTo(again.ListenUri!);
        link.Refusing = false;
        if (!lacksNothing)
        {
            await ResumeDecisionTests.ExpectNeedsALoadAsync(child, held: 2);
            Assert.Equal([1, 2], KeysOf(child));
            return;
        }

        var pass = await ResumedAsync(child, link);
        var next = await InsertAsync(child, 3);
        Assert.Equal([next.Position.Sequence], TransactionsOf(pass));
        Assert.Equal([1, 2, 3], KeysOf(child));
        Assert.Equal(next.Position, again.Position);
    }
}
