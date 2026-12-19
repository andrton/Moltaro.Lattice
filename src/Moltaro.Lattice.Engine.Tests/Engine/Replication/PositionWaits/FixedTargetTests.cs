using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.PositionWaits;

// A wait for a position has a fixed target and does not follow newer writes (decision on session
// consistency, "Meaning of a position"). The master writes the entity a read depends on, and then two
// more; a relay (FrameRelay) passes the transaction of the first to the child and holds back every frame
// after it. A wait on the child for the position of that write completes once the child has applied it,
// while the child is still behind its master, and a read then finds the entity.
public sealed class FixedTargetTests
{
    [Fact]
    public async Task A_wait_for_a_position_on_a_child_completes_at_that_position_while_later_writes_of_the_master_are_held_back()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var target = PositionSequence.Of(master.Position) + 1;
        var holding = false;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            holding |= frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) > target;

            return holding ? [] : [frame];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        var pieces = master.Set<PieceSchema.Piece>();

        var dependedOn = await pieces.InsertAsync(PieceSchema.Of(1, name: 8));
        await pieces.InsertAsync(PieceSchema.Of(2, name: 8));
        await pieces.InsertAsync(PieceSchema.Of(3, name: 8));

        await child.WaitForPositionAsync(dependedOn.Position).AsTask().WaitAsync(Bound);
        var read = child.Set<PieceSchema.Piece>().Get(1L);

        Assert.Equal(target, PositionSequence.Of(dependedOn.Position));
        Assert.NotNull(read);
        Assert.Equal(dependedOn.Position, child.Position);
        Assert.NotEqual(master.Position, child.Position);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(2L));
    }
}
