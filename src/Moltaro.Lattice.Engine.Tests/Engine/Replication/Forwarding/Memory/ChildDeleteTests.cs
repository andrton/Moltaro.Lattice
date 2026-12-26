using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete on a child is never refused for the child's own memory: the child keeps a reserve for one
// delete in its headroom, the estimate of one write and one frame of request. One delete takes it at a time;
// another waits within its deadline, SlowPeerTimeout from its call on the child's clock of delivery, and its
// token. The child holds a charged array that leaves no room (LeaveAbout) while its deletes are made.
public sealed class ChildDeleteTests
{
    private static readonly LatticeSchema Named = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Named",
              "Fields": [ { "Id": 1, "Name": "Name", "Type": "String" }, { "Id": 2, "Name": "Body", "Type": "String" } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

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

    // The reserve holds the largest request a delete sends in one frame: that of the longest String key whose
    // request is one frame, as the child encodes it.
    [Fact]
    public async Task A_single_delete_of_the_longest_String_key_whose_request_is_one_frame_commits_on_a_child_whose_budget_is_full()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(Named);
        var records = nodes.Child.Set("Named");
        var key = new string('k', LongestKeyInOneFrame(nodes.Child));
        var named = nodes.Master.Set("Named");
        var stored = await named.InsertAsync(new LatticeRecord(named.EntityType) { ["Name"] = key, ["Body"] = "body" }).AsTask().WaitAsync(Bound);
        await nodes.Child.WaitForPositionAsync(stored.Position, Bound);
        LatticeWriteResult deleted;

        using (var full = LeaveAbout(nodes.Child, 0, out _))
        {
            nodes.AtNextRequestFrame(full.Dispose);
            deleted = await records.DeleteAsync(key).AsTask().WaitAsync(Bound);
        }

        Assert.True(deleted.Changed);
        Assert.Equal(deleted.Position, nodes.Child.Position);
        Assert.Null(named.Get(key));
        Assert.Null(records.Get(key));
    }

    // The child stays full, so it cannot apply the delete its master committed: the call ends at the
    // SynchronizationTimeout of the child with the committed position, and the child applies the delete once
    // it has room.
    [Fact]
    public async Task A_single_delete_on_a_child_that_stays_full_reports_SynchronizationTimeout_with_the_committed_position()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(synchronizationTimeout: TimeSpan.FromMilliseconds(200));
        await nodes.StoreAsync(1);
        var position = nodes.Master.Position;
        LatticeException failure;

        using (LeaveAbout(nodes.Child, 0, out _))
        {
            failure = await Assert.ThrowsAsync<LatticeException>(() =>
                nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask().WaitAsync(Bound));
            Assert.Equal(position, nodes.Child.Position);
        }

        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        Assert.Equal(position.Sequence + 1, failure.CommittedPosition?.Sequence);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(1L));
        await nodes.Child.WaitForPositionAsync(failure.CommittedPosition!.Value, Bound);
        Assert.Null(nodes.Child.Set<PieceSchema.Piece>().Get(1L));
    }

    // The first delete is held once the child has charged it and before it is queued, so that no deadline of
    // its own runs while the second waits. The SlowPeerTimeout on the child's clock of delivery bounds the send of
    // its Applied too, so the clock moves only once the Applied of the pieces stored has left that send.
    [Theory]
    [InlineData("deadline")]
    [InlineData("token")]
    public async Task A_second_delete_on_a_full_child_waits_while_the_first_holds_the_reserve_and_ends_at_its_deadline_or_by_its_token_not_executed(string end)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(1, 2);
        await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master, nodes.ChildTime);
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

    // The first delete holds the reserve and is not queued yet, so nothing but the end of the connection ends the wait
    // of the second.
    [Fact]
    public async Task A_delete_that_waits_for_the_reserve_ends_at_once_not_executed_when_the_child_loses_its_master()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(1, 2);
        await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master, nodes.ChildTime);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var held = new HeldEngineCallback();
        using var full = LeaveAbout(nodes.Child, 0, out _);
        nodes.AtNextChildAdmission(held.Hold);
        var first = Task.Run(() => pieces.DeleteAsync(1L).AsTask());

        try
        {
            await held.ReachedAsync(first);
            var second = pieces.DeleteAsync(2L).AsTask();
            Assert.False(second.IsCompleted, "The second delete did not wait for the reserve.");

            await nodes.Master.CloseAsync().AsTask().WaitAsync(Bound);

            var refused = await Assert.ThrowsAsync<LatticeException>(() => second.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.False(held.HasContinued);
        }
        finally
        {
            held.Release();
        }

        var holder = await Assert.ThrowsAsync<LatticeException>(() => first.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, holder.Error);
    }

    // The length of the longest key of Named whose delete the child sends in one frame, found by halving between
    // a length of one frame and one of two, with the encoding of the child's request (Child.Forwarding.Forwarder).
    private static int LongestKeyInOneFrame(EngineDatabase child)
    {
        var table = child.Parts!.Tables.Stored(1);
        var oneFrame = 1;
        var twoFrames = Protocol.MaxDataPayload;

        Assert.Equal(1, FramesOfDelete(table, oneFrame));
        Assert.Equal(2, FramesOfDelete(table, twoFrames));

        while (twoFrames - oneFrame > 1)
        {
            var length = (oneFrame + twoFrames) / 2;
            if (FramesOfDelete(table, length) == 1)
            {
                oneFrame = length;
            }
            else
            {
                twoFrames = length;
            }
        }

        return oneFrame;
    }

    private static int FramesOfDelete(EntityTable table, int length)
    {
        var request = new OutgoingMessage();
        ForwardEncoding.WriteRequestHead(request, default);
        RequestEncoding.Write(request, table, WriteKindEnum.Delete, EntityKey.OfText(new string('k', length), 0), null, null, null, null);
        request.Complete();

        return request.FrameCount;
    }
}
