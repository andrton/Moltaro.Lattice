using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Child;

// The child charges the encoded request beside the write estimate or the batch input; a batch's request refers to
// its roots and charges the rest, here the commands of an update of about 64 KiB beside an insert of a 64 KiB piece.
// With room for the estimate or the input and 1 KiB more, the child refuses the write with WriteRejected and Memory,
// sends no request through the relay and stays connected; with room the same write succeeds and the child applies it.
public sealed class ForwardedRequestChargeTests
{
    private const long Limit = 16L * Segment;

    private const int Data = 64 * 1024;

    // What the budget leaves beside the estimate or the charge, far less than the request.
    private const long Slack = 1_024;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_on_a_child_whose_request_its_budget_cannot_hold_is_refused_with_Memory_sends_nothing_and_succeeds_with_the_room(bool batch)
    {
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), listen: true);
        var seeded = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound, Limit),
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        await child.WaitForPositionAsync(seeded.Position, Bound);
        var piece = PieceSchema.Of(2, 8, data: Data);
        var estimate = batch ? BuilderEstimate + MemberEstimate(child, piece) + UpdateEstimate(child, UpdateOf(child)) : UnitEstimate(1);

        using (LeaveAbout(child, estimate + Slack, out _))
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => WriteAsync(child, piece, batch).WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
        }

        Assert.DoesNotContain(relay.FromChild, frame => frame.Kind == FrameKindEnum.WriteRequest);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        ExpectAtRest(child, allocator);

        var written = await WriteAsync(child, piece, batch).WaitAsync(Bound);
        Assert.Equal(written.Position, child.Position);
        Assert.Equal(Data, child.Set<PieceSchema.Piece>().Get(2L)?.Data?.Length);
        Assert.Contains(relay.FromChild, frame => frame.Kind == FrameKindEnum.WriteRequest);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }

    private static Task<LatticeWriteResult> WriteAsync(EngineDatabase child, PieceSchema.Piece piece, bool batch)
    {
        if (!batch)
        {
            return child.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask();
        }

        var pieces = child.CreateWriteBatch();
        pieces.Insert(piece);
        pieces.Update(UpdateOf(child));
        return pieces.CommitAsync().AsTask();
    }

    // An update of the piece seeded on the master whose commands carry Data bytes, which its request copies.
    private static LatticeUpdate UpdateOf(EngineDatabase child)
    {
        var update = child.Set<PieceSchema.Piece>().CreateUpdate(1L);
        update.Assign("Data", new byte[Data]);
        return update;
    }
}
