using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 5: the deadline of every send of a Ready child (X6). The send, the notification
// of its timer and the publication of what the send carries are controlled separately: a notification taken
// before a send completed and delivered after it ends nothing; a write queued behind a withheld Applied gets a
// definite outcome when the deadline ends the link; an idle child is never ended. The child's socket withholds
// the Applied of a write of the master (EngineTestInputs.ChildSocketSend); the clock of delivery of the child
// carries only the timers of its pending requests and of its send.
public sealed class SendDeadlineProbes
{
    // The notification of the deadline of the Applied is taken while the send is held, the send completes,
    // then the clock passes the deadline twice over and the old notification is delivered.
    [Fact]
    public async Task A_deadline_notification_taken_before_its_send_completed_and_delivered_after_ends_nothing()
    {
        var time = new ControlledTime();
        using var withheld = new HeldEngineCallback();
        var holding = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = time,
            ChildSocketSend = async (socket, bytes, token) =>
            {
                if (Volatile.Read(ref holding) && IsApplied(bytes))
                {
                    Volatile.Write(ref holding, false);
                    await withheld.HoldAsync();
                }

                return await socket.SendAsync(bytes, SocketFlags.None, token);
            },
        });
        await NothingToSendAsync(master);
        Volatile.Write(ref holding, true);

        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        await withheld.ReachedAsync();
        var stale = time.QueueNotification();

        withheld.Release();
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "The send that completed left its deadline armed.");

        time.Advance(2 * Interval);
        stale();
        time.DeliverDueTimers();

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8));
        await Eventually.AtAsync(child, master.Position);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // A write is queued on the child while its Applied is withheld, so the write was never sent; the deadline of
    // the Applied ends the link. The write fails as not executed, and the master never has it.
    [Fact]
    public async Task A_write_queued_behind_a_withheld_Applied_fails_as_not_executed_when_the_deadline_ends_the_link()
    {
        var time = new ControlledTime();
        using var withheld = new HeldEngineCallback();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            AfterMasterLost = () => lost.TrySetResult(),
            ChildSocketSend = async (socket, bytes, token) =>
            {
                if (Volatile.Read(ref holding) && IsApplied(bytes))
                {
                    await withheld.HoldAsync();
                    return bytes.Length;
                }

                return await socket.SendAsync(bytes, SocketFlags.None, token);
            },
        });
        await NothingToSendAsync(master);
        Volatile.Write(ref holding, true);

        using (withheld)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
            await withheld.ReachedAsync();
            var arms = time.ArmCount;

            time.Advance(Interval / 2);
            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8)).AsTask();
            await Eventually.HoldsAsync(() => time.ArmCount > arms, "The write was not queued with its deadline.");

            time.Advance((Interval / 2) - Tick);
            time.DeliverDueTimers();
            Assert.False(lost.Task.IsCompleted);
            Assert.False(writing.IsCompleted);

            time.Advance(Tick);
            time.DeliverDueTimers();
            await lost.Task.WaitAsync(Bound);

            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Null(failure.CommittedPosition);
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        var status = child.GetLocalStatus();
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, status.Reason);
    }

    // A write of the master reaches the child, whose receive is held before it consumes it (so the child has not
    // applied it); the child then forwards a write whose request is sent whole, and the master holds its reply.
    // Once the receive goes on, the child applies the first write and its standalone Applied is withheld. The
    // deadline of the forwarded write ends the link: its outcome is uncertain, never a success, and a reply that
    // arrives later changes nothing.
    [Fact]
    public async Task A_forwarded_write_in_flight_when_the_link_ends_by_a_send_deadline_is_uncertain_and_never_a_stale_success()
    {
        var time = new ControlledTime();
        using var withheld = new HeldEngineCallback();
        using var reply = new HeldEngineCallback();
        using var received = new HeldEngineCallback();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = false;
        var holdReply = false;
        var holdReceive = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            BeforeMasterReplyDrain = async _ =>
            {
                if (Volatile.Read(ref holdReply))
                {
                    await reply.HoldAsync();
                }
            },
        });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = time,
            AfterMasterLost = () => lost.TrySetResult(),
            BeforeChildReceiveCompletion = async _ =>
            {
                if (Interlocked.Exchange(ref holdReceive, 0) == 1)
                {
                    await received.HoldAsync();
                }
            },
            ChildSocketSend = async (socket, bytes, token) =>
            {
                if (Volatile.Read(ref holding) && IsApplied(bytes))
                {
                    await withheld.HoldAsync();
                    return bytes.Length;
                }

                return await socket.SendAsync(bytes, SocketFlags.None, token);
            },
        });
        await NothingToSendAsync(master);

        using (withheld)
        using (reply)
        using (received)
        {
            Volatile.Write(ref holdReceive, 1);
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
            await received.ReachedAsync();

            Volatile.Write(ref holdReply, true);
            Volatile.Write(ref holding, true);
            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8)).AsTask();
            await reply.ReachedAsync();
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(2L));

            time.Advance(Interval / 4);
            received.Release();
            await withheld.ReachedAsync();

            time.Advance(Interval - (Interval / 4) - Tick);
            time.DeliverDueTimers();
            Assert.False(writing.IsCompleted);

            time.Advance(Tick);
            time.DeliverDueTimers();
            await lost.Task.WaitAsync(Bound);
            reply.Release();

            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        }
    }

    // An idle child, after sends that completed, part by part included: its clock moves far beyond the deadline.
    [Fact]
    public async Task An_idle_child_after_completed_sends_stays_connected_however_far_its_clock_moves()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = time,
            ChildSocketSend = async (socket, bytes, token) =>
            {
                // Every send goes one byte at a time, so every part restarts the deadline.
                return await socket.SendAsync(bytes[..1], SocketFlags.None, token);
            },
        });

        for (var id = 1; id <= 3; id++)
        {
            await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, name: 8)).AsTask().WaitAsync(Bound);
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(10 + id, name: 8));
            await Eventually.AtAsync(child, master.Position);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "A completed send left a deadline armed.");

            time.Advance(100 * Interval);
            time.DeliverDueTimers();
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }
    }

    // An empty master has nothing to wait for while the child's first Applied, of its load, may still be on its
    // way; once the master has the Applied of one write, the child has nothing left to send.
    private static async Task NothingToSendAsync(EngineDatabase master)
    {
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, name: 8));
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
    }

    private static bool IsApplied(ReadOnlyMemory<byte> bytes) =>
        WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.Applied;
}
