using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

public sealed class SilenceDuringWritesTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Receive_expiry_stops_take_and_final_byte_admission_before_completing_calls_or_cancelling_io(
        bool timer, bool finalByte)
    {
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var held = new HeldEngineCallback();
        var calls = new List<ForwardedCall>();
        var attempts = 0;
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == FrameKindEnum.WriteReply ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = delivery,
            BeforeChildWriteAdmission = (_, call) => calls.Add(call),
            ChildSocketSend = SendAsync,
            BeforeChildSendAdmission = bytes =>
            {
                if (bytes.Length == 1)
                {
                    retry.TrySetResult();
                    held.Hold();
                }
            },
            AfterMasterTimeout = token =>
            {
                using var cancellation = token.Register(release.Set);
                frozen.TrySetResult();
                release.Wait(Bound);
            },
        });
        await AwaitReceiveAsync(time);
        var original = child.Position;
        var pieces = child.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        Task? notifying = null;
        Task queued;
        try
        {
            await held.ReachedAsync(first);
            queued = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            Assert.Equal(1, child.GetLocalStatus().QueuedWrites);
            Assert.Equal(1, delivery.ArmedTimers);
            time.Advance(DefaultTimeout);
            if (timer)
            {
                notifying = Task.Run(time.DeliverDueTimers);
            }
            else
            {
                await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
            }

            await frozen.Task.WaitAsync(Bound);
            Assert.False(held.HasContinued);
            Assert.True(calls[0].Sender.Ended);
            Assert.False(first.IsCompleted);
            Assert.False(queued.IsCompleted);
            await ExpectFailureAsync(pieces.InsertAsync(PieceSchema.Of(4, 8)).AsTask(), LatticeErrorEnum.Unavailable);
            held.Release();
            await Eventually.HoldsAsync(() => calls[0].Request is null, "The sender did not release its first request.");
            Assert.Equal(0UL, calls[1].CorrelationId);
        }
        finally
        {
            release.Set();
            held.Release();
        }

        if (notifying is not null)
        {
            await notifying.WaitAsync(Bound);
        }

        await ExpectFailureAsync(first, finalByte ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.IndeterminateOutcome);
        await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
        await ExpectLossAsync(child, time, original);
        Assert.Equal(0, delivery.LiveTimers);
        Assert.Equal(0UL, calls[1].CorrelationId);
        Assert.Equal(1, attempts);
        Assert.Equal(finalByte, retry.Task.IsCompleted);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (bytes.Length != 1 && !WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
            {
                return await socket.SendAsync(bytes, SocketFlags.None, token);
            }

            Interlocked.Increment(ref attempts);
            if (finalByte)
            {
                await LoopbackLink.SendAsync(socket, bytes[..^1], token);
                return bytes.Length - 1;
            }

            // Report completion without forwarding this request. A socket's
            // successful count leaves delivery possible even on a silent link.
            await held.HoldAsync().WaitAsync(token);
            return bytes.Length;
        }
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
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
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
        var session = new LatticeSession(original);
        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8));
        batch.Insert(PieceSchema.Of(2, 8));
        var confirmed = batch.CommitAsync(session).AsTask();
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
        var error = await Assert.ThrowsAsync<LatticeException>(() => confirmed.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, error.Error);
        Assert.Equal(committed, error.CommittedPosition);
        Assert.Equal(committed, session.MinPosition);
        await ExpectFailureAsync(possible, LatticeErrorEnum.IndeterminateOutcome);
        await ExpectFailureAsync(incomplete, LatticeErrorEnum.Unavailable);
        await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
        Assert.Equal(0, delivery.LiveTimers);
        await Eventually.HoldsAsync(() => application.LiveTimers == 0, "The application wait retained its timer after loss.");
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
        await using var master = await OpenAsync(4L * Segment, new CountingNativeAllocator(), listen: true);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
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
        delivery.Advance(Tick);
        stale();
        Assert.Same(refusal, await RefusedAsync(writing, LatticeLimitEnum.Memory));
        Assert.Equal(2, frames);
        Assert.Equal(0, delivery.LiveTimers);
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
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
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
        await child.FollowingTask!.WaitAsync(Bound);
        time.Advance(DefaultTimeout);
        stale();
        Assert.Equal(LatticeStatusReasonEnum.WriteTimeout, child.GetLocalStatus().Reason);
        Assert.Equal(0, time.LiveTimers);
        Assert.Equal(0, delivery.LiveTimers);
    }
}
