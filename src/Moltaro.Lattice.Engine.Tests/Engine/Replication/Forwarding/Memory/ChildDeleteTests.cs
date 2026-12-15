using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete on a child is never refused for the child's own memory: the child keeps a reserve for one
// delete in its headroom, the estimate of one write and one frame of request. One delete takes it at a time;
// another waits within its deadline, SlowPeerTimeout from its call on the child's clock of delivery, and its
// token. The child holds a charged array that leaves no room (LeaveAbout) while its deletes are made.
public sealed class ChildDeleteTests
{
    // The array is let go once the master has received the request, so that what the child does after the
    // master has answered does not depend on it.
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

    // The first delete is held once the child has charged it and before it is queued, so that no deadline of
    // its own runs while the second waits.
    [Theory]
    [InlineData("deadline")]
    [InlineData("token")]
    public async Task A_second_delete_on_a_full_child_waits_while_the_first_holds_the_reserve_and_ends_at_its_deadline_or_by_its_token_not_executed(string end)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(1, 2);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var held = new HeldEngineCallback();
        using var cancellation = new CancellationTokenSource();
        var full = LeaveAbout(nodes.Child, 0, out _);

        try
        {
            nodes.AtNextChildAdmission(held.Hold);
            var first = Task.Run(() => pieces.DeleteAsync(1L).AsTask());
            await held.ReachedAsync(first);

            var second = pieces.DeleteAsync(2L, cancellation.Token).AsTask();
            Assert.False(second.IsCompleted, "The second delete did not wait for the reserve.");

            if (end == "token")
            {
                await cancellation.CancelAsync();
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
                Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            }
            else
            {
                nodes.ChildTime.Advance(ForwardingNodes.TimeLeft - ForwardingNodes.Tick);
                nodes.ChildTime.DeliverDueTimers();
                Assert.False(second.IsCompleted, "The second delete ended before its deadline.");

                nodes.ChildTime.Advance(ForwardingNodes.Tick);
                await Eventually.HoldsAsync(() =>
                {
                    nodes.ChildTime.DeliverDueTimers();
                    return second.IsCompleted;
                }, "The second delete did not end at its deadline.");

                var failure = await Assert.ThrowsAsync<LatticeException>(() => second);
                Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
                Assert.Null(failure.CommittedPosition);
            }

            held.Release();

            // A full child cannot apply what its master commits, which is not under test, as in the first test.
            full.Dispose();
            Assert.True((await first.WaitAsync(Bound)).Changed);
        }
        finally
        {
            held.Release();
            full.Dispose();
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(2L, nodes.Master.Set<PieceSchema.Piece>().Get(2L)?.Id);
        await nodes.ExpectTheChildKeptItsMasterAsync(3);
    }
}
