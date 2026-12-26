using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The time in which the master itself does not read a connection does not make the oldest change of that child older
// (docs/design/milestone-1-engine-contract.md, "A pause of the reading"). A healthy child, made by hand, sends two
// requests and behind them its Applied of a change made just before, while the master has no memory for a piece. Each
// request pauses the reading for half of the SlowPeerTimeout.
public sealed class PausesInARowTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    // The full frames of the first request: with 2 everything has arrived when the first pause ends, and one pause covers
    // it. With 4 the second request can arrive after it, and pauses the reading again.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_healthy_child_whose_Applied_waits_behind_two_pauses_of_the_reading_is_not_ended(int fullFrames)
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

        // The bodies are zeros: both requests are given up before anything reads them.
        var first = loaded.RequestFrames(1, new byte[(fullFrames * Protocol.MaxDataPayload) - sizeof(ulong) - ForwardPayload.HeadLength]);
        Assert.Equal(fullFrames, first.Count);
        var next = loaded.Peer.NextStreamSequence + (ulong)first.Count;
        var second = loaded.RequestFrames(2, new byte[200], firstSequence: next);
        var applied = Peer.AppliedFrame(master.Position.Sequence, next + (ulong)second.Count);
        byte[] bytes = [.. first.Concat(second).Append(applied).SelectMany(frame => frame.Bytes)];

        Task sending;
        using (LoadRoom.Leave(master, 0))
        {
            sending = loaded.Peer.SendBytesAsync(bytes, completedFrames: 0);
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The first piece does not wait.");
            for (var elapsed = Step; elapsed <= TimeSpan.FromSeconds(35); elapsed += Step)
            {
                operations.Advance(Step);
                delivery.Advance(Step);

                // What the master does at this time follows from the clocks in turns: a pause ends, a wait begins.
                for (var turn = 0; turn < 30; turn++)
                {
                    operations.DeliverDueTimers();
                    delivery.DeliverDueTimers();
                    await Task.Delay(10);
                }

                Assert.True(ConnectionProbe.Count(master) == 1, $"The master ended the healthy child after {elapsed.TotalSeconds} s.");
            }
        }

        await sending;
        await Eventually.HoldsAsync(() =>
        {
            operations.DeliverDueTimers();
            return master.Counters.PendingDeliveryBytes == 0;
        }, "The master did not read the Applied of the child.");
        Assert.Equal(1, ConnectionProbe.Count(master));
    }
}
