using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete on a child is never refused for the child's own memory: the child keeps a reserve for one
// delete in its headroom, the estimate of one write and one frame of request. The child holds a charged array
// that leaves no room (LeaveAbout) when the delete is made, and lets it go once the master has received the
// request, so that what the child does after the master has answered does not depend on that array.
public sealed class ChildDeleteTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_single_delete_on_a_child_whose_budget_is_full_is_forwarded_and_commits(bool present)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(1);
        var key = present ? 1L : 2L;
        var position = nodes.Master.Position;
        LatticeWriteResult deleted;

        using (var full = LeaveAbout(nodes.Child, 0, out _))
        {
            nodes.AtNextRequestFrame(full.Dispose);
            deleted = await nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(key).AsTask().WaitAsync(Bound);
        }

        Assert.Equal(present, deleted.Changed);
        Assert.Equal(position.Sequence + 1, deleted.Position.Sequence);
        Assert.Equal(deleted.Position, nodes.Child.Position);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(key));
        Assert.Null(nodes.Child.Set<PieceSchema.Piece>().Get(key));
    }
}
