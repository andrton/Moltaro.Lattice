using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// How a Faulted master lets go of children that do not help it, and that none of them is waited for by anybody else. The
// clock on which it ends slow peers moves only here.
public sealed class ConnectionsAtAFaultTests
{
    private static readonly TimeSpan SlowPeerTimeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    [Fact]
    public async Task A_child_that_reads_nothing_holds_up_neither_the_fault_nor_the_store_nor_another_child_and_is_reset_at_SlowPeerTimeout_from_the_fault()
    {
        var delivery = new ControlledTime();
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await faulting.OpenAsync(Inputs(faulting, delivery), slowPeerTimeout: SlowPeerTimeout);
        await Returning.InsertAsync(master, 1);
        using var silent = await SettledPeer.ConnectAsync(master);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(master.ListenUri!), Returning.ReturningByItself());
        await Returning.AnsweredAsync(child);
        Advance(delivery, TimeSpan.FromSeconds(7));

        await faulting.FaultAsync(id: 2);

        await faulting.StoreReleasedAsync();
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        await Returning.MasterServesAsync(master, children: 1);
        await Eventually.HoldsAsync(() => delivery.HasTimerDueIn(SlowPeerTimeout), "The Faulted master gives the silent child no time to end.");
        Advance(delivery, SlowPeerTimeout - Tick);
        ConnectionProbe.ExpectOneStands(master);
        Advance(delivery, Tick);
        await ConnectionProbe.NoneAsync(master);
    }

    // None of them holds the database, so a master that has ended owes them no order.
    [Fact]
    public async Task A_child_that_is_sent_its_load_or_waits_for_its_turn_or_has_not_introduced_itself_loses_a_Faulted_master_at_once()
    {
        var hellos = new HelloWaits();
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await faulting.OpenAsync(Inputs(faulting, hellos.Time, hellos.ObserveRead), loadLimit: 1);
        await Pieces.InsertBeyondALinkAsync(master);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var loading = await Peer.ConnectAsync(master.ListenUri!);
        await loading.SendAsync(handshake.Hello);
        await loading.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Schema);
        using var waiting = await Peer.ConnectAsync(master.ListenUri!);
        await waiting.SendAsync(handshake.Hello);
        await TurnMaster.WaitingAsync(master, 1);
        using var silent = await hellos.ConnectAsync(master);
        await Returning.MasterServesAsync(master, children: 3);

        await faulting.FaultAsync(id: 1_000);

        await ConnectionProbe.NoneAsync(master);
        await faulting.StoreReleasedAsync();
        foreach (var peer in new[] { loading, waiting, silent })
        {
            Assert.DoesNotContain(await peer.ReceiveUntilTheEndAsync(), frame => frame.Kind == FrameKindEnum.Closed);
        }
    }

    // Nobody gives a sign of life, so nothing but the clock given ends a silent peer.
    private static EngineTestInputs Inputs(FaultingMaster faulting, ControlledTime delivery, Action? beforeHelloRead = null) => new()
    {
        Time = TimeProvider.System,
        OperationTime = faulting.Operations,
        LeadershipTime = faulting.Leadership,
        DeliveryTime = delivery,
        SilenceTime = new StillTime(),
        ChildSilenceTime = new StillTime(),
        BeforeHelloRead = beforeHelloRead,
        DisableBackgroundMaintenance = true,
    };
}
