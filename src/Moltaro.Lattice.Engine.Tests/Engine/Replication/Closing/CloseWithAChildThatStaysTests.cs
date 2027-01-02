using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Closing;

// A master that closes sends each child Closed and waits, within a bound, for the child to end its side
// (docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading").
public sealed class CloseWithAChildThatStaysTests
{
    private static readonly TimeSpan SlowPeerTimeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    // Only the bound ends this connection: the child has confirmed every change and taken every byte, and it goes on giving
    // signs of life, on a clock apart from that of the bound. A tick before the bound the master still reads one.
    [Fact]
    public async Task A_close_ends_a_child_that_owes_nothing_and_never_ends_its_side_at_SlowPeerTimeout_and_not_a_tick_before()
    {
        var delivery = new ControlledTime();
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema),
            new EngineTestInputs { DeliveryTime = delivery, ChildSilenceTime = silence });
        using var child = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await ConfirmTheirLoadsAsync(master, silence, child);

        var closing = master.CloseAsync().AsTask();
        await child.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Closed);
        await delivery.AdvanceOnceArmedAsync(SlowPeerTimeout, SlowPeerTimeout - Tick);
        silence.Advance(Tick);
        await child.Peer.SendAsync(MasterSilence.Heartbeat(child.Peer.NextStreamSequence));
        await MasterWaitsAsync(silence);
        Assert.False(closing.IsCompleted, "The close ended before its bound, while a child stayed.");

        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await BoundedWait.ForAsync(closing, "The close of the master");
    }
}
