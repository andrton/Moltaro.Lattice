using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The time in which the master itself does not read a connection does not make the oldest change of that child older
// (docs/design/milestone-1-engine-contract.md, "A pause of the reading"). A healthy child, made by hand, sends two
// requests and behind them its Applied of a change made before, while the master has no memory for a piece. Each request
// pauses the reading for half of the SlowPeerTimeout. The change is half of it old when the first pause begins, so that a
// master that counts only one of the two pauses ends the child.
public sealed class PausesInARowTests
{
    private static readonly TimeSpan SlowPeerTimeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    [Fact]
    public async Task A_healthy_child_whose_Applied_waits_behind_two_pauses_of_the_reading_is_not_ended()
    {
        var operations = new ControlledTime();
        var delivery = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(
            ChildSilence.MasterOptions(MarkedRoot.Schema, memoryLimit: ForwardingNodes.Limit),
            new EngineTestInputs
            {
                OperationTime = operations,
                DeliveryTime = delivery,
                ChildSilenceTime = new ControlledTime(),
                SilenceTime = new ControlledTime(),
            });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master), receiveBuffer: null);
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes == 0, "The master did not read the first Applied.");
        var marked = master.Set("Marked");
        await marked.InsertAsync(MarkedRoot.RecordOf(marked.EntityType, "fresh"));
        await delivery.AdvanceOnceArmedAsync(SlowPeerTimeout, SlowPeerTimeout / 2);

        using (LoadRoom.Leave(master, 0))
        {
            // The bodies are zeros: both requests are given up before anything reads them. The second and the Applied come
            // once the master has read everything before them, so that the second pauses the reading anew.
            await SendAsync(loaded, loaded.RequestFrames(1, new byte[200]));
            await PauseForHalfOfTheTimeoutAsync(master, operations, delivery);
            await Eventually.HoldsAsync(() => operations.ArmedTimers == 0, "The master did not read on after the first pause.");

            var second = loaded.RequestFrames(2, new byte[200]);
            await SendAsync(loaded, second.Append(Peer.AppliedFrame(master.Position.Sequence, loaded.Peer.NextStreamSequence + (ulong)second.Count)));
            await PauseForHalfOfTheTimeoutAsync(master, operations, delivery);
        }

        await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes == 0, "The master did not read the Applied of the child.");
        Assert.Equal(1, master.Parts!.Delivery!.CursorCount);
        Assert.Equal(1, ConnectionProbe.Count(master));
    }

    private static Task SendAsync(LoadedPeer loaded, IEnumerable<WireFrame> frames)
    {
        var whole = frames.ToList();
        return loaded.Peer.SendBytesAsync((byte[])[.. whole.SelectMany(frame => frame.Bytes)], whole.Count);
    }

    private static async Task PauseForHalfOfTheTimeoutAsync(EngineDatabase master, ControlledTime operations, ControlledTime delivery)
    {
        await Eventually.HoldsAsync(() => ConnectionProbe.LeavesOutTheTime(master), "The master does not leave the time of its pause out.");

        // The clock of delivery first: a tail that counts the time ends the child before the master reads on.
        delivery.Advance(SlowPeerTimeout / 2);
        delivery.DeliverDueTimers();

        // The reading stops before the wait for memory is armed when the refusal of the request before it is not sent yet.
        await operations.AdvanceOnceArmedAsync(SlowPeerTimeout / 2, SlowPeerTimeout / 2);
    }
}
