using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// The master copies the body of a forwarded request into pieces charged to its budget as the frames
// arrive. A body announced below the memory limit whose later piece the budget cannot hold waits for
// memory until half of the time the call has left (ForwardingNodes.Deadline) and is then refused as one
// announced above it: the child's caller gets WriteRejected with Memory, the rest of the body is dropped,
// nothing of it is written, and the connection serves the next request.
public sealed class ForwardedBodyRefusalTests
{
    // More than one frame of the body fits, the whole body does not.
    private const int Room = 4 * Protocol.MaxFrame;

    private const int Body = 16 * Protocol.MaxFrame;

    [Fact]
    public async Task A_forwarded_body_whose_later_piece_the_master_cannot_hold_is_refused_and_the_next_request_is_served()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var source = nodes.Master.Set<PieceSchema.Piece>();
        await nodes.StoreAsync(1);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        var arms = nodes.Time.ArmCount;

        using (LeaveAbout(nodes.Master, Room, out _))
        {
            var writing = pieces.InsertAsync(PieceSchema.Of(2, 8, data: Body)).AsTask();
            await nodes.ExpectDeadlineArmedAsync(writing, arms);
            var refused = await nodes.EndsAtTheDeadlineAsync(writing);
            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
            Assert.Null(refused.OperationIndex);
        }

        Assert.Null(source.Get(2L));
        await pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask().WaitAsync(Bound);
        Assert.Equal(3L, source.Get(3L)?.Id);
        Assert.Null(pieces.Get(2L));
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }
}
