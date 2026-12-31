using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What becomes of the requests of a child whose connection is replaced. Each ends once, with what is known of it, and the
// engine sends none of them on the next connection.
public sealed class RequestsOverALossTests
{
    [Theory]
    [InlineData(ReturnPhaseEnum.Lost)]
    [InlineData(ReturnPhaseEnum.Pausing)]
    [InlineData(ReturnPhaseEnum.Asking)]
    [InlineData(ReturnPhaseEnum.Answered)]
    [InlineData(ReturnPhaseEnum.CatchingUp)]
    [InlineData(ReturnPhaseEnum.Back)]
    public async Task A_write_a_lock_request_a_release_and_a_wait_for_a_position_begun_at_any_moment_of_a_return_end_with_what_happened(int moment)
    {
        var phase = (ReturnPhaseEnum)moment;
        await using var nodes = await HeldReturn.OpenAsync(phase);
        var handle = await nodes.Child.Locks.AcquireExclusiveAsync(Team);
        var missed = await nodes.LoseAsync();

        var waiting = nodes.Child.WaitForPositionAsync(missed.Position, ReplicationNodes.BeyondTheBound).AsTask();
        var writing = InsertAsync(nodes.Child, 3);
        var locking = nodes.Child.Locks.AcquireExclusiveAsync("other").AsTask();
        var releasing = handle.DisposeAsync().AsTask();
        await releasing.WaitAsync(Bound);
        if (phase < ReturnPhaseEnum.CatchingUp)
        {
            await ErrorAsync(writing, LatticeErrorEnum.Unavailable);
            await ErrorAsync(locking, LatticeErrorEnum.Unavailable);
            Assert.False(waiting.IsCompleted, "The wait for a position ended while the child had no master.");
        }

        await nodes.ReturnAsync(missed);
        await waiting.WaitAsync(Bound);

        var refused = await RefusalAsync(writing);
        await using var granted = await GrantAsync(locking);
        if (phase == ReturnPhaseEnum.Back)
        {
            Assert.Null(refused);
            Assert.NotNull(granted);
        }

        var next = await InsertAsync(nodes.Child, 4);
        Assert.Equal(refused is null, nodes.Master.Set<PieceSchema.Piece>().Get(3L) is not null);
        Assert.Equal(KeysOf(nodes.Master), KeysOf(nodes.Child));
        Assert.Equal(next.Position, nodes.Master.Position);
        await using var rival = await nodes.Master.Locks.TryAcquireExclusiveAsync("other");
        Assert.Equal(granted is null, rival is not null);
        await using var released = await nodes.Master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
    }

    // The write is begun before the loss and stands just before the queue of the child until the child is back: it belongs
    // to the connection it was begun on.
    [Fact]
    public async Task A_write_begun_before_the_loss_ends_Unavailable_and_is_not_sent_on_the_next_connection()
    {
        using var queueing = new HeldEngineCallback();
        await using var nodes = await HeldReturn.OpenAsync(ReturnPhaseEnum.Back, (_, _) => queueing.Hold());
        var begun = Task.Run(() => InsertAsync(nodes.Child, 3));
        await queueing.ReachedAsync(begun);

        var missed = await nodes.LoseAsync();
        var pass = await nodes.ReturnAsync(missed);
        queueing.Release();

        await ErrorAsync(begun, LatticeErrorEnum.Unavailable);
        var next = await InsertAsync(nodes.Child, 4);
        Assert.Single(RequestsOf(pass));
        Assert.Equal(next.Position, nodes.Master.Position);
        Assert.Equal([1, 2, 4], KeysOf(nodes.Master));
    }

    // The network fails when the child has sent a part of the write.
    [Fact]
    public async Task A_write_that_was_not_sent_whole_ends_Unavailable_and_is_not_sent_again_when_the_child_is_back()
    {
        var part = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromChild = async (pass, frame) =>
        {
            if (pass.Number == 1 && frame.Kind == FrameKindEnum.WriteRequest)
            {
                part.TrySetResult();
                await Task.Delay(Timeout.Infinite);
            }

            return frame;
        };
        await using var child = await OpenChildAsync(link);

        // More than the buffers of both sockets of the link hold.
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: 32 * 1024 * 1024)).AsTask();
        await part.Task.WaitAsync(Bound);
        link.Cut();

        await ErrorAsync(writing, LatticeErrorEnum.Unavailable);
        var pass = await ResumedAsync(child, link);
        var next = await InsertAsync(child, 2);
        Assert.Single(RequestsOf(pass));
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(next.Position, master.Position);
    }

    // The master committed the write and its reply was lost. The change comes with the stream, once, and the first request
    // of the next connection has the first number.
    [Fact]
    public async Task A_write_whose_reply_was_lost_ends_IndeterminateOutcome_and_is_not_sent_again_and_its_status_can_be_asked_when_the_child_is_back()
    {
        var operations = new List<LatticeOperationId>();
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromMaster = (pass, frame) => ValueTask.FromResult<WireFrame?>(
            pass.Number == 1 && frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? Heartbeat(frame) : frame);
        await using var child = await OpenChildAsync(link, submitting: operations.Add);

        var writing = InsertAsync(child, 1);
        await Eventually.HoldsAsync(() => link.Passes[0].FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply), "The master did not answer the write.");
        link.Cut();

        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        var pass = await ResumedAsync(child, link);
        await Eventually.AtAsync(child, master.Position);
        Assert.Empty(RequestsOf(pass));
        Assert.Equal([1], KeysOf(child));
        var status = await child.GetOperationStatusAsync(operations[0]).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(1UL, Assert.Single(RequestsOf(pass)).CorrelationId);
        var next = await InsertAsync(child, 2);
        Assert.Equal(status.Result!.Value.Position.Sequence + 1, next.Position.Sequence);
        Assert.Equal(next.Position, master.Position);
    }

    // The system aborts the send of a request although no token asked for it. A part of such a send may have left, or all of it
    // (docs/design/milestone-1-engine-contract.md, "Waiting"): here nothing has, or the whole request.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_whose_send_the_system_aborts_ends_IndeterminateOutcome_and_is_neither_sent_again_nor_stored_twice(bool hasLeft)
    {
        var storage = new HeldPersistence(holding: hasLeft);
        var asks = new SocketAsks();
        await using var master = await OpenMasterAsync(new EngineTestInputs { Persistence = storage });
        try
        {
            await using var link = ReturningLink.Start(master.ListenUri!);
            await using var child = await OpenChildAsync(link, new EngineTestInputs { ChildSocketSend = SendAsync });

            // What the child says of its load does not share the send that is aborted.
            await AnsweredAsync(child);
            var start = master.Position.Sequence;
            var held = asks.HoldNextAsync();
            var writing = InsertAsync(child, 1);
            var sending = await held.WaitAsync(Bound);
            if (hasLeft)
            {
                // The master has the whole request and does not answer it yet.
                await storage.NextAsync();
            }

            sending.Abort();

            var end = await Eventually.EndsAsync(writing);
            Assert.True(asks.Count == 1, $"The child sent the request {asks.Count} times over the connection whose send was aborted. The write ended with {end?.Message ?? "success"}");
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(end).Error);
            await link.Passes[0].ChildEndedAsync();
            Assert.Equal(hasLeft ? 1 : 0, RequestsOf(link.Passes[0]).Length);

            // The next write is the only request of the next connection.
            var pass = await ResumedAsync(child, link);
            storage.ReleaseAll();
            var next = await InsertAsync(child, 2);
            Assert.Single(RequestsOf(pass));
            long[] stored = hasLeft ? [1, 2] : [2];
            Assert.Equal(stored, KeysOf(master));
            Assert.Equal(stored, KeysOf(child));
            Assert.Equal(start + (ulong)stored.Length, next.Position.Sequence);
            Assert.Equal(next.Position, master.Position);
        }
        finally
        {
            storage.ReleaseAll();
        }

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (!WireFrame.TakeAll(bytes.Span).Exists(frame => frame.Kind == FrameKindEnum.WriteRequest))
            {
                return await socket.SendAsync(bytes, SocketFlags.None, token);
            }

            if (hasLeft && asks.Count == 0)
            {
                await LoopbackLink.SendAsync(socket, bytes, token);
            }

            return await asks.SendAsync(socket, bytes, token);
        }
    }

    // Both writes have the number 1 on their connection. The first is still executed when the second arrives; its token
    // fires and its reply is made while the second waits.
    [Fact]
    public async Task The_reply_and_the_token_of_a_write_of_the_old_connection_do_not_reach_the_write_with_its_number_on_the_next()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenMasterAsync(new EngineTestInputs { Persistence = storage });
        try
        {
            await using var link = ReturningLink.Start(master.ListenUri!);
            await using var child = await OpenChildAsync(link);
            using var caller = new CancellationTokenSource();
            storage.Hold();
            var old = InsertAsync(child, 1, caller.Token);
            await storage.NextAsync();
            link.Cut();
            await ErrorAsync(old, LatticeErrorEnum.IndeterminateOutcome);

            var pass = await ResumedAsync(child, link);
            var fresh = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await Eventually.HoldsAsync(() => RequestsOf(pass).Length == 1, "The second write was not sent.");
            Assert.Equal(1UL, RequestsOf(pass)[0].CorrelationId);
            await caller.CancelAsync();
            Assert.False(fresh.IsCompleted);
            storage.ReleaseAll();

            var written = await fresh.WaitAsync(Bound);
            Assert.True(written.Changed);
            Assert.Equal(master.Position, written.Position);
            Assert.Equal([1, 2], KeysOf(child));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    private static WireFrame[] RequestsOf(LinkPass pass) => [.. pass.FromChild.Where(frame => frame.Kind == FrameKindEnum.WriteRequest)];

    // Null when the write succeeded; otherwise what it reported, which a write that never ran reports as Unavailable.
    private static async Task<LatticeException?> RefusalAsync(Task<LatticeWriteResult> writing)
    {
        if (await Record.ExceptionAsync(() => writing.WaitAsync(Bound)) is not { } failure)
        {
            return null;
        }

        var refusal = Assert.IsType<LatticeException>(failure);
        Assert.Equal(LatticeErrorEnum.Unavailable, refusal.Error);
        return refusal;
    }

    private static async Task<ILatticeLockHandle?> GrantAsync(Task<ILatticeLockHandle> locking)
    {
        try
        {
            return await locking.WaitAsync(Bound);
        }
        catch (LatticeException refusal)
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, refusal.Error);
            return null;
        }
    }
}
