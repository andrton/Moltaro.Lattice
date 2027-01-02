using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockLossTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unconfirmed_release_retires_just_that_link_and_preserves_the_body_error(bool loseRequest)
    {
        var time = new ControlledTime();
        var masterTime = new ControlledTime();
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = masterTime });
        await using var relay = FrameRelay.Start(master.ListenUri!, DropAcknowledgement);
        var options = ChildOptions(relay.Address);
        await using var left = await OpenChildAsync(options, new EngineTestInputs
        {
            OperationTime = time,
            ChildSocketSend = SendAsync,
        });
        await using var right = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var owner = await left.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = owner.LockLostToken;
        var other = await left.Locks.AcquireExclusiveAsync("other").AsTask().WaitAsync(Bound);
        var otherLost = other.LockLostToken;
        await using var blocker = await right.Locks.AcquireExclusiveAsync("blocked").AsTask().WaitAsync(Bound);
        var arms = masterTime.ArmCount;
        var pending = left.Locks.AcquireSharedAsync("blocked", Bound).AsTask();
        await Eventually.HoldsAsync(() => masterTime.ArmCount > arms, "The waiting reader never reached the master.");

        var work = WorkAsync();
        await dropped.Task.WaitAsync(Bound);
        var repeat = owner.DisposeAsync().AsTask();
        var rival = await right.Locks.TryAcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        Assert.Equal(loseRequest, rival is null);
        await time.AdvanceOnceArmedAsync(options.SlowPeerTimeout, options.SlowPeerTimeout - Tick);
        Assert.False(work.IsCompleted);
        Assert.False(repeat.IsCompleted);
        Assert.False(pending.IsCompleted);
        Assert.False(lost.IsCancellationRequested);

        Advance(time, Tick);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => work.WaitAsync(Bound));
        Assert.Equal("protected work", failure.Message);
        await repeat.WaitAsync(Bound);
        await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
        await DisconnectedAsync(left);
        Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, left.GetLocalStatus().Reason);
        Assert.True(lost.IsCancellationRequested);
        Assert.True(otherLost.IsCancellationRequested);
        await other.DisposeAsync().AsTask().WaitAsync(Bound);
        await using var next = rival ?? await right.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await owner.DisposeAsync().AsTask().WaitAsync(Bound);
        Assert.False(next.LockLostToken.IsCancellationRequested);
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync(Team));
        Assert.Equal(LatticeConnectionStateEnum.Connected, right.GetLocalStatus().Connection);

        async Task WorkAsync()
        {
            await using var edit = owner;
            throw new InvalidOperationException("protected work");
        }

        ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var frame = FirstFrame(bytes);
            if (loseRequest && frame.Kind == Request
                && LockCodec.ReadRequest(frame.Payload).Kind == LockRequestKindEnum.Release)
            {
                Assert.Equal(bytes.Length, frame.Bytes.Length);
                dropped.TrySetResult();
                return ValueTask.FromResult(bytes.Length);
            }

            return SendFrameAsync(socket, frame, token);
        }

        IEnumerable<WireFrame> DropAcknowledgement(WireFrame frame)
        {
            if (!loseRequest && IsReply(frame, LockReplyKindEnum.Retired))
            {
                dropped.TrySetResult();
                return [Heartbeat(frame)];
            }

            return [frame];
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    [InlineData("disconnect")]
    public async Task A_grant_lost_in_flight_cannot_leave_an_invisible_holder(string outcome)
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            IsReply(frame, LockReplyKindEnum.Granted) ? [Heartbeat(frame)] : [frame]);
        var options = ChildOptions(relay.Address);
        await using var child = await OpenChildAsync(options, new EngineTestInputs { OperationTime = time });
        using var cancel = new CancellationTokenSource();
        var pending = child.Locks.TryAcquireExclusiveAsync(Team, cancel.Token).AsTask();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => IsReply(frame, LockReplyKindEnum.Granted)),
            "No grant crossed the link.");
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        if (outcome == "disconnect")
        {
            relay.Cut();
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            await DisconnectedAsync(child);
        }
        else
        {
            if (outcome == "cancel")
            {
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
            }
            else
            {
                Advance(time, options.SlowPeerTimeout - Tick);
                Assert.False(pending.IsCompleted);
                Advance(time, Tick);
                await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            }

            var request = Assert.Single(relay.FromChild, frame =>
                frame.Kind == Request && LockCodec.ReadRequest(frame.Payload).Kind == LockRequestKindEnum.Cancel);
            Assert.Equal(1UL, LockCodec.ReadRequest(request.Payload).Id);
            Assert.Contains(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Retired));
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }

        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
    }

    [Fact]
    public async Task Evicting_a_child_that_cannot_apply_invalidates_both_its_owner_and_its_waiter()
    {
        var delivery = new ControlledTime();
        var operation = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(5);
        await using var master = await DeliveryMaster.OpenAsync(timeout: timeout, inputs: new EngineTestInputs
        {
            // Apart: the change grows too old while the request for the lock, seen by the timer it arms, has time left.
            DeliveryTime = delivery,
            OperationTime = operation,
        });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == FrameKindEnum.Transaction ? [Heartbeat(frame)] : [frame]);
        await using var child = await OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() });
        var edit = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = edit.LockLostToken;
        var waiting = await QueueAsync(child, operation, shared: true);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The transaction never reached the relay.");

        Advance(delivery, timeout - Tick);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);
        Assert.False(lost.IsCancellationRequested);
        Assert.False(waiting.IsCompleted);
        Advance(delivery, Tick);
        await DisconnectedAsync(child);
        await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        Assert.True(lost.IsCancellationRequested);
        Assert.Equal(0, master.Counters.PendingDeliveryBytes);
        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await edit.DisposeAsync().AsTask().WaitAsync(Bound);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
    }

    [Fact]
    public async Task A_missing_cancellation_confirmation_invalidates_other_grants_on_that_link()
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == Reply && LockCodec.ReadReply(frame.Payload, LeadershipLine.Empty).Id == 2 ? [Heartbeat(frame)] : [frame]);
        var options = ChildOptions(relay.Address);
        await using var child = await OpenChildAsync(options, new EngineTestInputs { OperationTime = time });
        var owner = await child.Locks.AcquireSharedAsync("other").AsTask().WaitAsync(Bound);
        var lost = owner.LockLostToken;
        using var cancel = new CancellationTokenSource();
        var waiting = child.Locks.AcquireExclusiveAsync(Team, cancel.Token).AsTask();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => IsReply(frame, LockReplyKindEnum.Granted)
            && LockCodec.ReadReply(frame.Payload, LeadershipLine.Empty).Id == 2), "The grant did not reach the relay.");
        await cancel.CancelAsync();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => IsReply(frame, LockReplyKindEnum.Retired)),
            "No cancellation acknowledgement reached the relay.");
        await using var fresh = await master.Locks.AcquireExclusiveAsync(Team, TimeSpan.Zero);

        await time.AdvanceOnceArmedAsync(options.SlowPeerTimeout, options.SlowPeerTimeout - Tick);
        Assert.False(lost.IsCancellationRequested);
        Advance(time, Tick);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        await DisconnectedAsync(child);
        Assert.True(lost.IsCancellationRequested);
        Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, child.GetLocalStatus().Reason);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        await owner.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_busy_reply_fails_try_and_its_cleanup_keeps_the_link_usable(bool shared)
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            IsReply(frame, LockReplyKindEnum.Busy) ? [Heartbeat(frame)] : [frame]);
        var options = ChildOptions(relay.Address);
        await using var child = await OpenChildAsync(options, new EngineTestInputs { OperationTime = time });
        await using (await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound))
        {
            var pending = shared
                ? child.Locks.TryAcquireSharedAsync(Team).AsTask()
                : child.Locks.TryAcquireExclusiveAsync(Team).AsTask();
            await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => IsReply(frame, LockReplyKindEnum.Busy)),
                "The master never refused the incompatible request.");
            Advance(time, options.SlowPeerTimeout - Tick);
            Assert.False(pending.IsCompleted);
            Advance(time, Tick);
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            Assert.DoesNotContain(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Busy));
            var cancel = Assert.Single(relay.FromChild, frame => frame.Kind == Request
                && LockCodec.ReadRequest(frame.Payload).Kind == LockRequestKindEnum.Cancel);
            var retired = Assert.Single(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Retired));
            Assert.Equal(LockCodec.ReadRequest(cancel.Payload).Id, LockCodec.ReadReply(retired.Payload, LeadershipLine.Empty).Id);
        }

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        await using var next = await child.Locks.AcquireExclusiveAsync(Team, TimeSpan.Zero).AsTask().WaitAsync(Bound);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
    }
}
