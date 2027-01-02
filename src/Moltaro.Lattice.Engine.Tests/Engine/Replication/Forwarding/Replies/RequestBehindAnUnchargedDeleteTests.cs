using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// At a full budget a Durable master executes a forwarded delete whose reply it cannot charge, and its store holds the
// commit. A request the child sends behind it waits within the bound of a piece and is then refused, so that the master
// reads on (docs/design/milestone-1-engine-contract.md, "A pause of the reading"). Every peer here gives its requests an
// hour, so the bound is half of SlowPeerTimeout from the start of the pause.
public sealed class RequestBehindAnUnchargedDeleteTests
{
    private static readonly TimeSpan Bounded = ReplyNodes.SlowPeerTimeout / 2;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_stays_when_its_acknowledgement_lies_behind_a_request_that_waits_for_a_held_commit(bool status)
    {
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(store: store);
        var applied = await PublishFillerAsync(nodes);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        using var left = LoadRoom.Leave(nodes.Master, 0);

        await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
        await held.ReachedAsync();
        await nodes.Peer.SendRequestAsync(2, status ? [ForwardPayload.Status] : DeleteOfFiller());
        await nodes.Peer.Peer.SendAppliedAsync(applied);
        await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the delete.");
        Assert.True(nodes.Master.Counters.PendingDeliveryBytes > 0);

        nodes.Advance(Bounded);
        Assert.Equal(LatticeErrorEnum.Unavailable, (await nodes.Peer.ReceiveReplyAsync(2)).Refusal?.Error);
        await Eventually.HoldsAsync(() => nodes.Master.Counters.PendingDeliveryBytes == 0, "The master did not read the acknowledgement.");
        nodes.Advance(ReplyNodes.SlowPeerTimeout - Bounded);

        held.Release();
        Assert.Null((await nodes.Peer.ReceiveReplyAsync(1)).Refusal);
        Assert.Null(LoadedPeer.RevisionOfCode(nodes.Master));
        Assert.True(HoldsFiller(nodes));
        Assert.Equal(1, ConnectionProbe.Count(nodes.Master));
    }

    // An acknowledgement right behind the delete is read while the store holds its commit: nothing waits before a request.
    [Fact]
    public async Task An_acknowledgement_right_behind_a_held_delete_is_read()
    {
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(store: store);
        var applied = await PublishFillerAsync(nodes);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        using var left = LoadRoom.Leave(nodes.Master, 0);

        await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
        await held.ReachedAsync();
        await nodes.Peer.Peer.SendAppliedAsync(applied);
        await Eventually.HoldsAsync(() => nodes.Master.Counters.PendingDeliveryBytes == 0, "The master did not read the acknowledgement.");

        Assert.False(nodes.Paused);
        held.Release();
        Assert.Null((await nodes.Peer.ReceiveReplyAsync(1)).Refusal);
    }

    // The sender is held before it takes the first refusal: the master then owes two uncharged replies and takes no more.
    [Fact]
    public async Task Requests_behind_the_first_one_given_up_are_refused_without_another_wait_and_two_uncharged_replies_are_owed_at_most()
    {
        const int Behind = 8;
        using var drain = new HeldEngineCallback();
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(beforeReplyDrain: async _ => await drain.HoldAsync(), store: store);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, 0);

        await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
        await held.ReachedAsync();
        await nodes.SendStatusRequestsAsync(2, Behind);
        await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the delete.");
        Assert.Equal(1, nodes.Accepted - taken);

        nodes.Advance(Bounded);
        await drain.ReachedAsync();
        var owed = await SettledAsync(nodes) - taken;
        drain.Release();
        Assert.Equal(2, owed);

        for (var id = 2UL; id < 2 + Behind; id++)
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, (await nodes.Peer.ReceiveReplyAsync(id)).Refusal?.Error);
        }

        held.Release();
        Assert.Null((await nodes.Peer.ReceiveReplyAsync(1)).Refusal);
    }

    [Fact]
    public async Task A_request_behind_a_delete_whose_commit_ends_within_the_bound_is_executed()
    {
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(store: store);
        await PublishFillerAsync(nodes);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        using var left = LoadRoom.Leave(nodes.Master, 0);

        await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
        await held.ReachedAsync();
        await nodes.Peer.SendRequestAsync(2, DeleteOfFiller());
        await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the delete.");
        nodes.Advance(Bounded - Tick);
        held.Release();

        Assert.Null((await nodes.Peer.ReceiveReplyAsync(1)).Refusal);
        Assert.Null((await nodes.Peer.ReceiveReplyAsync(2)).Refusal);
        Assert.False(HoldsFiller(nodes));
    }

    // The public call of a child: a status request given up behind its own delete is Unknown, and the child stays.
    [Fact]
    public async Task A_status_lookup_of_a_child_given_up_behind_its_held_delete_is_Unknown_and_the_child_stays_connected()
    {
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(store: store);
        await using var child = await ReplicationNodes.OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var marked = child.Set("Marked");
        var written = await marked.InsertAsync(MarkedRoot.RecordOf(marked.EntityType, "filler")).AsTask().WaitAsync(Bound);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        using var left = LoadRoom.Leave(nodes.Master, 0);

        var delete = marked.DeleteAsync("code").AsTask();
        await held.ReachedAsync(delete);
        var status = child.GetOperationStatusAsync(written.OperationId).AsTask();
        await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the delete.");
        nodes.Operations.Advance(Bounded);
        nodes.Operations.DeliverDueTimers();

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await status.WaitAsync(Bound)).State);
        Assert.False(delete.IsCompleted);
        held.Release();
        await delete.WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, (await child.GetOperationStatusAsync(written.OperationId).AsTask().WaitAsync(Bound)).State);
    }

    // Neither the success of the delete nor the unknown outcome in its place can be recorded, so the master goes on owing the
    // reply that the request behind the delete waits for.
    [Fact]
    public async Task A_delete_whose_uncharged_reply_cannot_be_recorded_holds_up_neither_the_end_of_its_connection_nor_the_close()
    {
        var failures = 0;
        FailingStep? record = null;
        record = new FailingStep("The queue of the replies could not grow.", failed: () =>
        {
            failures++;
            record!.FailAt(1);
        });
        var store = new ControlledProvider();
        await using var nodes = await ReplyNodes.OpenAsync(store: store, beforeReplyRecord: record.Reach);
        using var held = new HeldEngineCallback();
        store.Committing = _ => held.HoldAsync();
        using (LoadRoom.Leave(nodes.Master, 0))
        {
            await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
            await held.ReachedAsync();
            await nodes.SendStatusRequestsAsync(2, 1);
            await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the delete.");
            record.FailAt(1);

            held.Release();

            await ConnectionProbe.NoneAsync(nodes.Master);
            Assert.Equal(2, failures);
        }

        Assert.Null(await Eventually.EndsAsync(nodes.Master.CloseAsync().AsTask(), "the close of the master"));
    }

    // The requests the master has taken once it takes none at ten looks in a row.
    private static async Task<int> SettledAsync(ReplyNodes nodes)
    {
        var accepted = 0;
        var looks = 0;
        await Eventually.HoldsAsync(() =>
        {
            var before = accepted;
            accepted = nodes.Accepted;
            looks = accepted == before ? looks + 1 : 0;
            return looks == 10;
        }, "The master did not stop taking requests.");

        return accepted;
    }

    // A transaction the peer has received and not acknowledged; its sequence.
    private static async Task<ulong> PublishFillerAsync(ReplyNodes nodes)
    {
        var marked = nodes.Master.Set("Marked");
        var written = await marked.InsertAsync(MarkedRoot.RecordOf(marked.EntityType, "filler")).AsTask().WaitAsync(Bound);
        await nodes.Peer.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && frame.EndsABody);
        return written.Position.Sequence;
    }

    private static byte[] DeleteOfFiller() =>
        ForwardPayload.Request(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf("filler"), []);

    private static bool HoldsFiller(ReplyNodes nodes) => nodes.Master.Set("Marked").TryGet("filler", out _, out _);
}
