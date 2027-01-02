using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// What a child does with its writes under way when its master falls silent. The clock of the silence is apart from those of
// the deadlines of the writes and of their waits for application, so that a test decides which of them passes first.
public sealed class SilenceDuringWritesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_expiry_stops_take_and_final_byte_admission_before_completing_calls_or_cancelling_io(bool finalByte)
    {
        await using var writes = await WritesInFlight.StartAsync(finalByte);
        Task notifying;
        try
        {
            writes.Time.Advance(DefaultTimeout);
            notifying = Task.Run(writes.Time.DeliverDueTimers);

            await writes.Frozen.Task.WaitAsync(Bound);
            Assert.False(writes.Held.HasContinued);
            Assert.True(writes.Calls[0].Sender.Ended);
            Assert.False(writes.First.IsCompleted);
            Assert.False(writes.Queued.IsCompleted);
            await ExpectFailureAsync(writes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 8)).AsTask(), LatticeErrorEnum.Unavailable);
            writes.Held.Release();
            await Eventually.HoldsAsync(() => writes.Calls[0].Request is null, "The sender did not release its first request.");
            Assert.Equal(0UL, writes.Calls[1].CorrelationId);
        }
        finally
        {
            writes.Release();
        }

        await notifying.WaitAsync(Bound);

        await ExpectFailureAsync(writes.First, finalByte ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.IndeterminateOutcome);
        await ExpectFailureAsync(writes.Queued, LatticeErrorEnum.Unavailable);
        await ExpectLossAsync(writes.Child, writes.Time, writes.Original);
        await ReplicationNodes.PausesAsync(writes.Child, writes.Delivery);
        Assert.Equal(0UL, writes.Calls[1].CorrelationId);
        Assert.Equal(1, writes.Attempts);
        Assert.Equal(finalByte, writes.Retry.Task.IsCompleted);
        Assert.Null(writes.Master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(writes.Master.Set<PieceSchema.Piece>().Get(2L));
    }

    // A byte that comes before the reader decides is an arrival, also once the deadline has passed by the clock: the
    // link stays and the change is applied. The writes in flight end at their own deadline, which ends the link before
    // the held send goes on, and neither reaches the master; the relay drops every WriteReply.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_byte_at_the_receive_deadline_keeps_the_link_and_the_writes_in_flight_end_unexecuted_at_their_own_deadline(bool finalByte)
    {
        await using var writes = await WritesInFlight.StartAsync(finalByte);
        try
        {
            var waits = writes.Time.ArmCount;
            writes.Time.Advance(DefaultTimeout);
            await writes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));

            await writes.Child.WaitForPositionAsync(writes.Master.Position).AsTask().WaitAsync(Bound);
            await AwaitReceiveAsync(writes.Time, waits);
            Assert.Equal(0, writes.Time.DeliverDueTimers());
            Assert.False(writes.Frozen.Task.IsCompleted);
            Assert.Equal(LatticeConnectionStateEnum.Connected, writes.Child.GetLocalStatus().Connection);
            Assert.False(writes.Calls[0].Sender.Ended);
            Assert.False(writes.First.IsCompleted);
            Assert.False(writes.Queued.IsCompleted);

            writes.Delivery.Advance(Interval);
            writes.Delivery.DeliverDueTimers();
            await ExpectFailureAsync(writes.First, finalByte ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.IndeterminateOutcome);
            await ExpectFailureAsync(writes.Queued, LatticeErrorEnum.Unavailable);
            Assert.False(writes.Held.HasContinued);
        }
        finally
        {
            writes.Release();
        }

        await Eventually.HoldsAsync(() => writes.Calls[0].Request is null, "The sender did not release its first request.");
        await ReplicationNodes.PausesAsync(writes.Child, writes.Delivery);
        var status = writes.Child.GetLocalStatus();
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.WriteTimeout, status.Reason);
        Assert.Equal(writes.Master.Position, status.Position);
        Assert.Equal(0, status.QueuedWrites);
        Assert.Equal(0, writes.Time.LiveTimers);
        Assert.Equal(0UL, writes.Calls[1].CorrelationId);
        Assert.Equal(1, writes.Attempts);
        Assert.Equal(finalByte, writes.Retry.Task.IsCompleted);
        Assert.Null(writes.Master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(writes.Master.Set<PieceSchema.Piece>().Get(2L));
    }

    [Fact]
    public async Task One_loss_preserves_a_known_commit_a_possible_commit_an_incomplete_send_and_queued_cancellation()
    {
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        var application = new ControlledTime();
        var thirdFrames = 0;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == FrameKindEnum.Transaction || frame.Kind == FrameKindEnum.WriteReply && frame.CorrelationId != 1 ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = delivery,
            PositionWaitTime = application,
            ChildSocketSend = SendAsync,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
        });
        var original = child.Position;
        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8));
        batch.Insert(PieceSchema.Of(2, 8));
        var confirmed = batch.CommitAsync().AsTask();
        await Eventually.HoldsAsync(() => application.ArmedTimers == 1, "The batch did not enter the wait for local application.");
        var committed = master.Position;
        await AwaitReceiveAsync(time);
        time.Advance(DefaultTimeout);
        // The timer is due, but neither a timer nor a receive completion
        // has observed expiry. Previously admitted writes can still arrive.
        var pieces = child.Set<PieceSchema.Piece>();
        var possible = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply && frame.CorrelationId == 2),
            "The master did not answer the second write.");
        var incomplete = pieces.InsertAsync(PieceSchema.Of(4, 8, data: 170_000)).AsTask();
        await blocked.Task.WaitAsync(Bound);
        var queued = pieces.InsertAsync(PieceSchema.Of(5, 8)).AsTask();
        using var cancelled = new CancellationTokenSource();
        var withdrawn = pieces.InsertAsync(PieceSchema.Of(6, 8), cancelled.Token).AsTask();
        await cancelled.CancelAsync();
        Assert.Equal(cancelled.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound))).CancellationToken);
        Assert.Equal(1, child.GetLocalStatus().QueuedWrites);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original);
        await ExpectFailureAsync(possible, LatticeErrorEnum.IndeterminateOutcome);
        await ExpectFailureAsync(incomplete, LatticeErrorEnum.Unavailable);
        await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
        await ReplicationNodes.PausesAsync(child, delivery);
        Assert.False(confirmed.IsCompleted);
        application.Advance(new LatticeDatabaseOptions().SynchronizationTimeout);
        Assert.Equal(1, application.DeliverDueTimers());
        var error = await Assert.ThrowsAsync<LatticeException>(() => confirmed.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, error.Error);
        Assert.Equal(committed, error.CommittedPosition);
        await Eventually.HoldsAsync(() => application.LiveTimers == 0, "The application wait retained its timer after its end.");
        Assert.Equal(0, application.ArmedTimers);
        Assert.Equal(original.Sequence + 2, master.Position.Sequence);
        Assert.Equal([1L, 2L, 3L], master.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
        Assert.Empty(pieces.Enumerate());
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "FrameConnection");

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var frame = WireFrame.TakeAll(bytes.Span).SingleOrDefault(frame => frame.Kind == FrameKindEnum.WriteRequest);
            if (frame is { CorrelationId: 3, EndsABody: false } && ++thirdFrames == 2)
            {
                blocked.TrySetResult();
                await Task.Delay(Bound, token);
                throw new TimeoutException("The child did not interrupt its blocked send.");
            }

            await LoopbackLink.SendAsync(socket, bytes, token);
            return bytes.Length;
        }
    }

    [Fact]
    public async Task An_early_batch_memory_refusal_survives_silence_while_sending_the_remaining_frames()
    {
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        long body = 0;
        long arrays = 0;
        await using var master = await OpenAsync(4L * Segment, new CountingNativeAllocator(), listen: true, delivery: new StillTime());
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = delivery,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = (_, call) =>
            {
                body = call.Request.BodyLength;
                arrays = call.RequestBytes - call.Request.BodyLength;
            },
            ChildSocketSend = SendAsync,
        });
        await AwaitReceiveAsync(time);
        var previous = time.ArmCount;
        var original = child.Position;
        var idle = ExpectAtRest(child, allocator).Charged;

        // A body announced above the MemoryLimit of the master is refused at its first frame.
        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8, data: (int)(4L * Segment)));
        batch.Insert(PieceSchema.Of(2, 8));
        var writing = batch.CommitAsync().AsTask();
        await blocked.Task.WaitAsync(Bound);
        var refusal = await RefusedAsync(writing, LatticeLimitEnum.Memory);
        await AwaitReceiveAsync(time, previous);
        Assert.True(body > 4L * Segment);
        Assert.Equal(idle + body + arrays, child.Budget.Charged);
        var stale = delivery.QueueNotification();
        delivery.Advance(Interval - Tick);
        time.Advance(DefaultTimeout);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original);
        await ReplicationNodes.PausesAsync(child, delivery);
        delivery.Advance(Tick);
        stale();
        Assert.Same(refusal, await RefusedAsync(writing, LatticeLimitEnum.Memory));
        Assert.Equal(2, frames);
        Assert.Empty(master.Set<PieceSchema.Piece>().Enumerate());
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "FrameConnection");

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest) && ++frames == 2)
            {
                blocked.TrySetResult();
                await Task.Delay(Bound, token);
                throw new TimeoutException("The child's remaining send was never cancelled.");
            }

            await LoopbackLink.SendAsync(socket, bytes, token);
            return bytes.Length;
        }
    }

    [Fact]
    public async Task A_heartbeat_cannot_extend_a_write_deadline_or_overwrite_its_decided_loss_reason()
    {
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind switch
        {
            FrameKindEnum.WriteReply => [Heartbeat(frame.StreamSequence)],
            FrameKindEnum.Transaction => [],
            _ => [frame],
        });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = delivery,
            BeforeChildReceiveCompletion = _ =>
            {
                if (delivery.GetTimestamp() == 0)
                {
                    delivery.Advance(Interval / 2);
                }

                return ValueTask.CompletedTask;
            },
        });
        await AwaitReceiveAsync(time);
        var previous = time.ArmCount;
        var stale = time.QueueNotification();
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await AwaitReceiveAsync(time, previous);
        Assert.Single(relay.ToChild, frame => frame.Kind == FrameKindEnum.Heartbeat);
        Assert.Equal((Interval / 2).Ticks, delivery.GetTimestamp());
        delivery.Advance(Interval / 2);
        Assert.Equal(1, delivery.DeliverDueTimers());
        await ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await ReplicationNodes.PausesAsync(child, delivery);
        time.Advance(DefaultTimeout);
        stale();
        Assert.Equal(LatticeStatusReasonEnum.WriteTimeout, child.GetLocalStatus().Reason);
        Assert.Equal(0, time.LiveTimers);
    }
}
