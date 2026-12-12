using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

public sealed class DeliveryStreamTests
{
    // One 20-byte transaction header, a 1-byte Write and 8-byte length, a type, sequence, member and
    // layout version, then the payload of the Piece without its arena header, and the ASCII name.
    internal const int Small = 20 + 1 + 8 + 4 + 8 + 4 + 4 + (PieceSchema.FixedSize - 32) + 8;

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public async Task Continuous_writes_stop_accumulating_for_a_peer_that_sends_no_applied()
    {
        await using var master = await DeliveryMaster.OpenAsync(limit: 3 * Small);
        var hello = await Handshake.RecordAsync(master);
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == 0,
            "The original connection is still registered.");
        using var lagging = await Peer.ConnectAsync(master.ListenUri!);
        await lagging.SendAsync(hello.Hello);
        await lagging.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        var pieces = master.Set<PieceSchema.Piece>();

        for (var id = 1; id <= 4; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 8)).AsTask().WaitAsync(Bound);
            var transaction = Assert.Single(await lagging.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction));
            Assert.Equal(Small, transaction.Payload.Length);
            Assert.Equal(id * Small, master.Counters.PendingDeliveryBytes);
        }

        for (var id = 5; id <= 20; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);
        }

        Assert.Equal(0, master.InspectHeld().DeliveryCapacityBytes);
        Assert.Equal(0, master.InspectHeld().DeliveryMetadataCapacityBytes);
        Assert.DoesNotContain(await lagging.ReceiveUntilTheEndAsync(), frame => frame.Kind == FrameKindEnum.Closed);
        Assert.NotNull(pieces.Get(20L));
    }
}
