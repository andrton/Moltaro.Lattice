using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A close of a master whose fault ends its connections: it joins that work wherever it meets it, its child hears of the end
// once, and nothing of the master is left. The clock on which the master ends slow peers moves only here.
public sealed class CloseOfAFaultedMasterTests : IDisposable
{
    private static readonly TimeSpan SlowPeerTimeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    private readonly CountingNativeAllocator _memory = new();

    private readonly ControlledTime _delivery = new();

    private readonly ClosedPort _port = new();

    public void Dispose() => _port.Dispose();

    [Fact]
    public async Task A_close_that_begins_before_the_fault_has_ended_a_connection_ends_and_leaves_nothing()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        using var telling = new HeldEngineCallback();
        var master = await OpenAsync(faulting, telling.Hold);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address), new EngineTestInputs());
        await faulting.FaultAsync(id: 1);
        await telling.ReachedAsync();

        var closing = master.CloseAsync().AsTask();
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        telling.Release();

        await ExpectNothingLeftAsync(faulting, master, closing, link, child);
    }

    // The silent child keeps the connections from ending. The close gives it no time of its own.
    [Fact]
    public async Task A_close_that_begins_while_a_connection_of_a_Faulted_master_ends_ends_at_SlowPeerTimeout_from_the_fault_and_leaves_nothing()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await OpenAsync(faulting);
        using var silent = await SettledPeer.ConnectAsync(master);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address), new EngineTestInputs());
        await Returning.AnsweredAsync(child);
        await faulting.FaultAsync(id: 1);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        await Returning.MasterServesAsync(master, children: 1);
        Advance(_delivery, TimeSpan.FromSeconds(7));

        var closing = master.CloseAsync().AsTask();
        Advance(_delivery, SlowPeerTimeout - TimeSpan.FromSeconds(7) - Tick);
        ConnectionProbe.ExpectOneStands(master);
        Assert.False(closing.IsCompleted, "The close ended while a connection of the master stood.");
        Advance(_delivery, Tick);

        await ExpectNothingLeftAsync(faulting, master, closing, link, child);
    }

    [Fact]
    public async Task A_close_that_begins_after_the_fault_has_ended_every_connection_ends_and_leaves_nothing()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await OpenAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address), new EngineTestInputs());
        await faulting.FaultAsync(id: 1);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        await ConnectionProbe.NoneAsync(master);

        var closing = master.CloseAsync().AsTask();

        await ExpectNothingLeftAsync(faulting, master, closing, link, child);
    }

    // The stop of the listener, the last step of the fault, begins with a look at the clock of the delivery, which nothing else
    // of a MemoryOnly master without a child reads.
    [Fact]
    public async Task A_close_after_a_fault_that_could_not_begin_to_stop_the_listener_stops_it_reports_that_failure_and_leaves_nothing()
    {
        var failure = new InvalidOperationException("The test failed the start of the stop.");
        var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenAsync(faulting, () => _delivery.BeforeNextTimestamp(() => throw failure));
        await faulting.FaultAsync(id: 1);

        var closing = master.CloseAsync().AsTask();

        Assert.Same(failure, await Eventually.EndsAsync(closing, "the close of the Faulted master"));
        ExpectNothingHeld(faulting, master);
    }

    // The listener gives its children a time to take the end, by one timer; the connection of the child has its own by then.
    // The child never gives its master up for its silence, so it knows of the end only by what the master does.
    [Fact]
    public async Task A_close_after_a_fault_that_could_not_time_the_end_of_its_children_stops_the_listener_reports_that_failure_and_leaves_nothing()
    {
        var failure = new InvalidOperationException("The clock could make no timer.");
        var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address),
            new EngineTestInputs { Time = TimeProvider.System, SilenceTime = new StillTime() });
        await Returning.AnsweredAsync(child);
        var failed = _delivery.FailNextTimerAsync(state => state is PeerDeadline, failure);
        await faulting.FaultAsync(id: 1);
        await BoundedWait.ForAsync(failed, "The wait for the timer that could not be made");

        var closing = master.CloseAsync().AsTask();

        Assert.Same(failure, await Eventually.EndsAsync(closing, "the close of the Faulted master"));
        await Eventually.HoldsAsync(() => child.GetLocalStatus().Reason is LatticeStatusReasonEnum.MasterClosed or LatticeStatusReasonEnum.ConnectionLost,
            () => $"The child does not know that its master has ended: {Returning.Describe(child)}.");
        ExpectNothingHeld(faulting, master);
    }

    private Task<EngineDatabase> OpenAsync(FaultingMaster faulting, Action? beforeFaultNotification = null) => faulting.OpenAsync(new EngineTestInputs
    {
        Time = TimeProvider.System,
        OperationTime = faulting.Operations,
        LeadershipTime = faulting.Leadership,
        DeliveryTime = _delivery,
        ChildSilenceTime = new StillTime(),
        Allocator = _memory,
        Listener = _port.Socket,
        BeforeFaultNotification = beforeFaultNotification,
        DisableBackgroundMaintenance = true,
    }, _port.Address, SlowPeerTimeout);

    // No task, no timer, no socket, no charge and no native memory of the master, and one Closed for the child.
    private async Task ExpectNothingLeftAsync(FaultingMaster faulting, EngineDatabase master, Task closing, FrameRelay link, EngineDatabase child)
    {
        await BoundedWait.ForAsync(closing, "The close of the Faulted master");

        ExpectNothingHeld(faulting, master);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Single(link.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
    }

    private void ExpectNothingHeld(FaultingMaster faulting, EngineDatabase master)
    {
        Assert.Equal((0, 0, 0), (_delivery.LiveTimers, faulting.Operations.LiveTimers, faulting.Leadership.LiveTimers));
        Assert.True(_port.Socket.SafeHandle.IsClosed, "The closed master still listens at its address.");
        Assert.Equal(0, master.Budget.Charged);
        _memory.ExpectEverythingReturned();
    }
}
