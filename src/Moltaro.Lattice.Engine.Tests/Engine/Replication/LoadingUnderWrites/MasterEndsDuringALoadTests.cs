using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A master that closes, or faults and is not closed, while a child loads. The clock of delivery moves only when the test
// moves it, so an end without a move has waited for nothing.
public sealed class MasterEndsDuringALoadTests
{
    private static readonly TimeSpan Timeout = BuildingChild.Timeout;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_ends_a_child_in_its_base_at_once(bool durable)
    {
        await using var nodes = await LoadingPeer.OpenAsync(durable, largeBase: true);
        await nodes.StandInBaseAsync();
        await nodes.WriteAsync(1);

        await BoundedWait.ForAsync(nodes.Master.CloseAsync().AsTask(), "The close of the master");

        Assert.False(await nodes.Peer.EndedInOrderAsync(), "The master ended the child in order, not by a reset.");
    }

    // The deadline of a send rests during the build, and the bound of a close does not: also a send that has stood still for
    // an hour takes no longer.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_close_ends_a_child_that_goes_on_building_at_SlowPeerTimeout_and_not_a_tick_before(bool durable, bool stands)
    {
        using var held = new HeldMasterSend(FrameKindEnum.Transaction);
        await using var nodes = await LoadingPeer.OpenAsync(durable, beforeSend: stands ? held.WaitAsync : null);
        await nodes.LoadAsync();
        await nodes.WriteAsync(1);
        if (stands)
        {
            await held.EnteredAsync();
            Pass(nodes.Delivery, TimeSpan.FromHours(1));
        }

        var closing = nodes.Master.CloseAsync().AsTask();
        await nodes.Delivery.AdvanceOnceArmedAsync(Timeout, Timeout - Tick);
        Assert.False(closing.IsCompleted || held.Interrupted, "The close ended the child that builds before its bound.");

        Pass(nodes.Delivery, Tick);
        if (stands)
        {
            await held.CancelledAsync();
            held.Dispose();
        }

        await BoundedWait.ForAsync(closing, "The close of the master");
    }

    // The child gets every change made before the close, and then learns of it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_becomes_ready_within_the_bound_of_the_close_has_every_change_and_the_close_waits_no_longer(bool again)
    {
        await using var nodes = await BuildingChild.OpenAsync(again);
        var last = (await nodes.WriteAsync()).Position;
        var closing = nodes.Master.CloseAsync().AsTask();
        await Eventually.HoldsAsync(() => nodes.Delivery.HasTimerDueIn(Timeout), "The master does not wait for its child.");
        nodes.Link.Refusing = true;

        nodes.Release();

        await BoundedWait.ForAsync(closing, "The close of the master");
        await nodes.OpenedAsync();
        await Returning.AwayAsync(nodes.Child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Equal((last, 1), (nodes.Child.Position, nodes.Loads));
    }

    // It cannot read the rest of its database any more.
    [Fact]
    public async Task A_master_whose_leadership_ends_ends_a_child_in_its_base()
    {
        await using var nodes = await LoadingPeer.OpenAsync(durable: true, largeBase: true);
        await nodes.StandInBaseAsync();

        await LoseTheLeadershipAsync(nodes.Master, nodes.Store!);
        await nodes.Peer.ReceiveUntilTheEndAsync();

        await MasterServesAsync(nodes.Master, children: 0);
    }

    // The child has everything that will ever come from this master. It hears of the end at once, or after its build, for which
    // the master gives it time.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_child_that_builds_or_has_just_become_ready_when_the_leadership_of_its_master_ends_has_every_change_and_learns_of_the_end_without_a_close(bool again, bool ready)
    {
        var store = new ControlledProvider();
        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup { Store = store });
        var last = (await nodes.WriteAsync()).Position;
        if (ready)
        {
            nodes.Release();
            await nodes.FollowsAsync();
        }

        nodes.Link.Refusing = true;
        await LoseTheLeadershipAsync(nodes.Master, store);
        if (!ready)
        {
            await Eventually.HoldsAsync(() => store.Released && ConnectionProbe.Drains(nodes.Master), "The Faulted master does not wait for its child.");
            nodes.Release();
        }

        await nodes.OpenedAsync();
        await Returning.AwayAsync(nodes.Child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Equal((last, 1), (nodes.Child.Position, nodes.Loads));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Master.State);
    }

    // The child has built for a while when the master faults, and that time does not count.
    [Fact]
    public async Task A_fault_ends_a_child_that_goes_on_building_at_SlowPeerTimeout_from_the_fault_and_not_a_tick_before()
    {
        await using var nodes = await LoadingPeer.OpenAsync(durable: false);
        await nodes.LoadAsync();
        Pass(nodes.Delivery, TimeSpan.FromSeconds(7));

        await MasterFault.FaultAsync(nodes.Master, id: 1_000);

        await nodes.Delivery.AdvanceOnceArmedAsync(Timeout, Timeout - Tick);
        ConnectionProbe.ExpectOneStands(nodes.Master);
        Pass(nodes.Delivery, Tick);
        await MasterServesAsync(nodes.Master, children: 0);
    }

    private static async Task LoseTheLeadershipAsync(EngineDatabase master, ControlledProvider store)
    {
        store.Confirming = _ => Task.FromResult(false);
        store.Committing = _ => throw new LatticeException(LatticeErrorEnum.LeadershipLost, "Another session leads.");
        await Assert.ThrowsAsync<LatticeException>(() => Returning.InsertAsync(master, 100_000).WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
    }
}
