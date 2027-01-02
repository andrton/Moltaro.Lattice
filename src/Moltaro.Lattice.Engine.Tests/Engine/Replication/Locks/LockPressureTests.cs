using System.Collections.Concurrent;
using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockPressureTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_budget_refuses_only_new_requests_and_still_allows_cancel_and_release(bool childFull)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        var constrained = childFull ? nodes.Child : nodes.Master;
        var before = constrained.Budget.Charged;
        using var cancel = new CancellationTokenSource();
        var edit = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = edit.LockLostToken;
        var pending = await QueueAsync(nodes.Child, nodes.Time, cancellationToken: cancel.Token);
        Assert.True(constrained.Budget.Charged > before);
        using (LoadRoom.Leave(constrained, 0))
        {
            var refused = nodes.Child.Locks.TryAcquireSharedAsync("new name").AsTask();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => refused.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            if (childFull)
            {
                Assert.Equal(LatticeLimitEnum.Memory, failure.Limit);
            }

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
            await edit.DisposeAsync().AsTask().WaitAsync(Bound);
            Assert.False(lost.IsCancellationRequested);
            Assert.Equal(LatticeConnectionStateEnum.Connected, nodes.Child.GetLocalStatus().Connection);
        }

        await Eventually.HoldsAsync(() => constrained.Budget.Charged == before, "The connection retained its claim budget.");
        await using var next = await nodes.Child.Locks.AcquireExclusiveAsync(Team, TimeSpan.Zero).AsTask().WaitAsync(Bound);
        await nodes.ExpectTheChildKeptItsMasterAsync(1);
    }

    [Fact]
    public async Task A_release_cannot_pass_a_forwarded_write_waiting_for_memory_or_its_publication()
    {
        var storage = new HeldPersistence();
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage);
        await using var other = await OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var independent = await other.Locks.AcquireSharedAsync("other").AsTask().WaitAsync(Bound);
        var otherLost = independent.LockLostToken;
        var owner = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        try
        {
            Task<LatticeWriteResult> writing;
            Task release;
            using (LoadRoom.Leave(nodes.Master, 0))
            {
                var value = PieceSchema.Of(1, 8, data: 2 * Protocol.MaxDataPayload);
                writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(value).AsTask();
                await nodes.ExpectPieceAttemptsAsync(writing, 1);
                await nodes.ExpectPieceWaitingAsync(writing);
                release = owner.DisposeAsync().AsTask();
                await independent.DisposeAsync().AsTask().WaitAsync(Bound);
                Assert.False(otherLost.IsCancellationRequested);
                Assert.True(nodes.Master.Budget.HasWaiter);
                Assert.False(release.IsCompleted);
                Assert.Null(await nodes.Master.Locks.TryAcquireSharedAsync(Team));
            }

            await storage.NextAsync();
            await using var marker = await nodes.Child.Locks.AcquireExclusiveAsync("marker").AsTask().WaitAsync(Bound);
            Assert.False(release.IsCompleted);
            Assert.False(writing.IsCompleted);
            Assert.Null(await other.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
            storage.ReleaseAll();
            await release.WaitAsync(Bound);
            await using var next = await other.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
            Assert.Equal(2 * Protocol.MaxDataPayload, other.Set<PieceSchema.Piece>().Get(1L)!.Data!.Length);
            Assert.Equal((await writing.WaitAsync(Bound)).Position, other.Position);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_queued_writer_cannot_block_applied_positions_write_replies_or_unrelated_lock_traffic()
    {
        var answered = new ConcurrentDictionary<ulong, bool>();
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var nodes = await ForwardingNodes.OpenAsync(relay: true, lockReply: HoldTheSecondAnswer);
        await WaitForAcknowledgementAsync(nodes.Master);
        var child = nodes.Child;
        await using var owner = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        using var cancel = new CancellationTokenSource();
        var waiting = await QueueAsync(child, nodes.Time, cancellationToken: cancel.Token);
        var pieces = child.Set<PieceSchema.Piece>();
        for (var index = 0; index < 32; index++)
        {
            await using var hold = await child.Locks.AcquireSharedAsync($"independent:{index}").AsTask().WaitAsync(Bound);
            var result = await pieces.InsertAsync(PieceSchema.Of(index + 1, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(result.Position, child.Position);
            Assert.False(waiting.IsCompleted);
        }

        await WaitForAcknowledgementAsync(nodes.Master);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        late.SetResult();

        // The master releases the credit of a reply when it sends the reply: the figures to return to are read
        // once it has answered every lock request of the child.
        await Eventually.HoldsAsync(() => AnsweredEveryRequest(nodes.Relay), "The master did not answer every lock request.");
        var initial = child.Budget.Charged;
        var masterBudget = nodes.Master.Budget.Charged;
        for (var index = 0; index < 32; index++)
        {
            await using var hold = await child.Locks.AcquireExclusiveAsync($"completed:{index}").AsTask().WaitAsync(Bound);
        }

        await Eventually.HoldsAsync(() => child.Budget.Charged == initial && nodes.Master.Budget.Charged == masterBudget,
            "Completed lock requests retained their connection budget.");
        Assert.Null(await nodes.Master.Locks.TryAcquireSharedAsync(Team));

        // The master answers a cancelled acquisition and its cancellation, and the child's call ends at the first
        // answer. Holding the second makes every run need the wait for the master's answers before the figures are read.
        ValueTask HoldTheSecondAnswer(LockReply reply) =>
            reply.Kind == LockReplyKindEnum.Retired && !answered.TryAdd(reply.Id, true) ? new ValueTask(late.Task) : ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Release_behind_a_stalled_send_keeps_previously_queued_writes_in_front_of_it()
    {
        using var firstSend = new HeldEngineCallback();
        ChildSender? sender = null;
        await using var master = await OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(relay.Address, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (queue, _) => sender = queue,
            BeforeChildSendAdmission = bytes =>
            {
                if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
                {
                    firstSend.Hold();
                }
            },
        });
        var edit = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var pieces = child.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        Task<LatticeWriteResult> second;
        Task release;
        try
        {
            await firstSend.ReachedAsync(first);
            second = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await Eventually.HoldsAsync(() => sender?.QueuedCount == 1, "The second write did not enter the queue.");
            release = edit.DisposeAsync().AsTask();
            Assert.False(release.IsCompleted);
            Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        }
        finally
        {
            firstSend.Release();
        }

        await release.WaitAsync(Bound);
        var frames = relay.FromChild.Where(frame => frame.Kind is FrameKindEnum.WriteRequest or Request).ToArray();
        Assert.Equal(4, frames.Length);
        Assert.Equal(LockRequestKindEnum.Acquire, LockCodec.ReadRequest(frames[0].Payload).Kind);
        Assert.Equal(FrameKindEnum.WriteRequest, frames[1].Kind);
        Assert.Equal(1UL, frames[1].CorrelationId);
        Assert.Equal(FrameKindEnum.WriteRequest, frames[2].Kind);
        Assert.Equal(2UL, frames[2].CorrelationId);
        Assert.Equal(LockRequestKindEnum.Release, LockCodec.ReadRequest(frames[3].Payload).Kind);
        await using var read = await master.Locks.AcquireSharedAsync(Team, TimeSpan.Zero);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(2L));
        await Task.WhenAll(first, second).WaitAsync(Bound);
        await WaitForAcknowledgementAsync(master);
    }

    [Fact]
    public async Task A_stalled_lock_frame_uses_the_same_send_deadline_as_forwarded_writes()
    {
        var delivery = new ControlledTime();
        using var held = new HeldEngineCallback();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        var options = ForwardingDeadline.Options(link.Address);
        await using var child = await OpenChildAsync(options, new EngineTestInputs
        {
            DeliveryTime = delivery,
            AfterMasterLost = () => lost.TrySetResult(),
            ChildSocketSend = SendAsync,
        });
        await WaitForAcknowledgementAsync(master, delivery);
        var pending = child.Locks.TryAcquireExclusiveAsync(Team).AsTask();
        try
        {
            await held.ReachedAsync(pending);
            Advance(delivery, options.SlowPeerTimeout - Tick);
            Assert.False(pending.IsCompleted);
            Assert.False(lost.Task.IsCompleted);
            Advance(delivery, Tick);
            await lost.Task.WaitAsync(Bound);
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, child.GetLocalStatus().Reason);
        }
        finally
        {
            held.Release();
        }

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var frame = FirstFrame(bytes);
            if (frame.Kind == Request)
            {
                await held.HoldAsync();
                return bytes.Length;
            }

            return await SendFrameAsync(socket, frame, token);
        }
    }
}
