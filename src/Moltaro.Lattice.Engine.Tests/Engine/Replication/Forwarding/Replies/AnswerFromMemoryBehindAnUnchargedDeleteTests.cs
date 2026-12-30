using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// At a full budget a MemoryOnly master has a forwarded delete wait for a place for its result, its reply uncharged. A
// request behind it whose answer the master holds in memory takes the place of a refusal: it is answered at once, on
// an operation clock that nothing moves. Anything behind both waits within its bound as before
// (docs/design/milestone-1-engine-contract.md, "A pause of the reading").
public sealed class AnswerFromMemoryBehindAnUnchargedDeleteTests
{
    [Fact]
    public async Task A_repeat_whose_receipt_is_in_memory_is_answered_at_once_while_the_delete_before_it_still_waits() =>
        await BehindAWaitingDeleteAsync(async (nodes, original) =>
        {
            var repeat = nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(5L, original.OperationId).AsTask();

            Assert.Equal(original, await repeat.WaitAsync(Bound));
        });

    [Fact]
    public async Task A_status_request_is_answered_from_memory_at_once_while_the_delete_before_it_still_waits() =>
        await BehindAWaitingDeleteAsync(async (nodes, original) =>
        {
            var status = await nodes.Child.GetOperationStatusAsync(original.OperationId).AsTask().WaitAsync(Bound);

            Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
            Assert.Equal(original.Position, status.Result!.Value.Position);
        });

    // The sender is held before it takes the reply of the status request, so the master owes two uncharged replies: the
    // delete's and that one. A delete behind them, which has no answer yet, is taken only once its bound has passed.
    [Fact]
    public async Task A_request_behind_an_answer_from_memory_still_waits_within_its_bound_and_is_refused()
    {
        using var drain = new HeldEngineCallback();
        await using var nodes = await ReplyNodes.OpenAsync(beforeReplyDrain: async _ => await drain.HoldAsync());
        using var left = LoadRoom.Leave(nodes.Master, 0);
        using var cancel = new CancellationTokenSource();
        var marked = nodes.Master.Set("Marked");
        var local = await OperationMaster.FillUntilWaitingAsync(() => marked.DeleteAsync("absent", cancel.Token));
        var taken = nodes.Accepted;
        try
        {
            await nodes.Peer.SendRequestAsync(1, LoadedPeer.DeleteOfCode());
            await Eventually.HoldsAsync(() => nodes.Accepted - taken == 1, "The master did not take the delete.");
            await nodes.SendStatusRequestsAsync(2, 1);
            await drain.ReachedAsync();
            await nodes.Peer.SendRequestAsync(3, DeleteOf("other"));
            await Eventually.HoldsAsync(() => nodes.Paused, "The master did not pause its reading behind the two replies.");
            Assert.Equal(2, nodes.Accepted - taken);

            nodes.Advance(ReplyNodes.SlowPeerTimeout / 2);
            drain.Release();

            Assert.Equal(StatusReply, (await ReplyBodyAsync(nodes, 2))[0]);
            Assert.Equal(LatticeErrorEnum.Unavailable, (await nodes.Peer.ReceiveReplyAsync(3)).Refusal?.Error);
            Assert.True(marked.TryGet("code", out _, out _), "The delete before them was executed.");
        }
        finally
        {
            await cancel.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
    }

    // At a full budget the child's delete of 6 waits for a place for its result, with its reply uncharged; the check runs
    // behind it with the child's delete of 5, whose receipt the master holds, and arms no timer.
    private static async Task BehindAWaitingDeleteAsync(Func<ForwardingNodes, LatticeWriteResult, Task> check)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: TimeSpan.FromHours(1));
        var records = nodes.Child.Set<PieceSchema.Piece>();
        var original = await records.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        using var full = LoadRoom.Leave(nodes.Master, 0);
        using var cancel = new CancellationTokenSource();
        var local = await OperationMaster.FillUntilWaitingAsync(nodes.Master.Set<PieceSchema.Piece>(), cancel.Token);
        try
        {
            await Eventually.HoldsAsync(() => nodes.Time.ArmedTimers > 0, "The local delete never waited for admission.");
            var before = nodes.Time.ArmCount;
            var waiting = records.DeleteAsync(6L).AsTask();
            await nodes.ExpectDeadlineArmedAsync(waiting, before);
            var arms = nodes.Time.ArmCount;

            await check(nodes, original);

            Assert.Equal(arms, nodes.Time.ArmCount);
            Assert.False(nodes.Master.Budget.HasWaiter, "The request behind the delete waited for memory.");
            await nodes.ExpectEndedAtTheDeadlineAsync(waiting);
        }
        finally
        {
            await cancel.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
    }

    // The first byte of the reply to a status request (Replication.Forwarding.ForwardEncoding.WriteStatus), which a
    // refusal does not have.
    private const byte StatusReply = 3;

    private static async Task<byte[]> ReplyBodyAsync(ReplyNodes nodes, ulong id)
    {
        var frames = await nodes.Peer.Peer.ReceiveUntilAsync(frame => ReplyNodes.EndsTheReply(frame, id));
        return ForwardPayload.BodyOf([.. frames.Where(frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == id)]);
    }

    private static byte[] DeleteOf(string key) =>
        ForwardPayload.Request(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf(key), []);
}
