using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

public sealed class ReceiveDeadlineTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task Short_reads_of_one_frame_never_give_its_last_byte_a_later_deadline(int ticks)
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == FrameKindEnum.Transaction ? [] : [frame]);
        await using var link = new FrameInShortReads(relay.Address, time, ticks);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildReceiveCompletion = link.ObserveAsync,
        });
        await AwaitReceiveAsync(time);
        var original = child.Position;
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The transaction did not reach the relay.");
        var bytes = TransactionPayload.SingleFrameAt(relay, later.Position).Bytes;
        await link.SendAsync(bytes);
        var waiting = child.WaitForPositionAsync(later.Position, Bound).AsTask();
        if (ticks < 0)
        {
            await waiting.WaitAsync(Bound);
            Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }
        else
        {
            await ExpectFailureAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
            await ExpectLossAsync(child, time, original);
            Assert.Null(child.Set<PieceSchema.Piece>().Get(1L));
            Assert.DoesNotContain(Acknowledged.By(relay), sequence => sequence > original.Sequence);
        }
    }

    [Theory]
    [InlineData("checksum", -1)]
    [InlineData("checksum", 0)]
    [InlineData("sequence", -1)]
    [InlineData("sequence", 0)]
    public async Task A_malformed_reply_cannot_hide_receive_expiry_or_confirm_a_write(string damage, int ticks)
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? [] : [frame]);
        await using var link = new FrameInShortReads(relay.Address, time, ticks);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = new ControlledTime(),
            BeforeChildReceiveCompletion = link.ObserveAsync,
        });
        await AwaitReceiveAsync(time);
        var original = child.Position;
        var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
            "The reply did not reach the relay.");
        var reply = Assert.Single(relay.FromMaster, frame => frame.Kind == FrameKindEnum.WriteReply);
        var damaged = damage switch
        {
            "checksum" => reply.WithDamagedCheck(),
            "sequence" => reply.WithStreamSequence(reply.StreamSequence + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };

        // The last byte decides both frame validity and elapsed time.
        // No timer runs before the receiver must make that decision.
        await link.SendAsync(damaged.Bytes);
        await ExpectFailureAsync(write, LatticeErrorEnum.IndeterminateOutcome);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(original, child.Position);
        var status = child.GetLocalStatus();
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(ticks < 0 ? LatticeStatusReasonEnum.Unknown : LatticeStatusReasonEnum.MasterTimeout, status.Reason);
    }

    [Theory]
    [InlineData("silence")]
    [InlineData("partial frame")]
    [InlineData("partial transaction")]
    public async Task A_stalled_stream_ends_at_the_original_deadline_and_retains_only_the_last_whole_change(string stall)
    {
        var time = new ControlledTime();
        var reads = 0;
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
        var original = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var frames = 0;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.Transaction)
            {
                return [frame];
            }

            if (++frames != 1 || stall == "silence")
            {
                return [];
            }

            return [stall == "partial frame" ? new WireFrame(frame.Bytes[..^1]) : frame];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs
        {
            SilenceTime = time,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildReceiveCompletion = _ =>
            {
                Interlocked.Increment(ref reads);
                return ValueTask.CompletedTask;
            },
        });
        await AwaitReceiveAsync(time);
        var firstWait = time.ArmCount;
        time.Advance(DefaultTimeout / 2);
        var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(2, 8));
        batch.Insert(PieceSchema.Of(3, 8, data: 170_000));
        var later = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await Eventually.AtAsync(healthy, later.Position);
        if (stall == "partial frame")
        {
            await Eventually.HoldsAsync(() => Volatile.Read(ref reads) > 0, "The child did not receive the prefix.");
        }

        if (stall == "partial transaction")
        {
            await AwaitReceiveAsync(time, firstWait);
            time.Advance(DefaultTimeout / 2);
        }

        var local = child.Set<PieceSchema.Piece>();
        using var cancelled = new CancellationTokenSource();
        var waiting = local.GetAsync(2L, new LatticeSession(later.Position)).AsTask();
        var cancelling = local.GetAsync(2L, new LatticeSession(later.Position), cancelled.Token).AsTask();
        Assert.False(cancelling.IsCompleted);
        await cancelled.CancelAsync();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.WaitAsync(Bound));
        Assert.Equal(cancelled.Token, cancellation.CancellationToken);

        time.Advance(DefaultTimeout / 2 - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(waiting.IsCompleted);
        Assert.Equal(original.Position, child.Position);
        Assert.Null(local.Get(2L));
        time.Advance(Tick);
        // A short read of the prefix can itself observe expiry before the timer.
        var delivered = time.DeliverDueTimers();
        if (stall != "partial frame")
        {
            Assert.Equal(1, delivered);
        }

        await ExpectLossAsync(child, time, original.Position);
        await ExpectFailureAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
        await ExpectFailureAsync(local.GetAsync(2L, new LatticeSession(later.Position)).AsTask(), LatticeErrorEnum.SynchronizationTimeout);
        await ExpectFailureAsync(local.InsertAsync(PieceSchema.Of(4, 8)).AsTask(), LatticeErrorEnum.Unavailable);
        Assert.Equal(8, local.Get(1L)?.Name.Length);
        Assert.Null(local.Get(2L));
        Assert.Null(local.Get(3L));
        Assert.NotNull(healthy.Set<PieceSchema.Piece>().Get(3L));
        await relay.ChildEndedAsync();
        Assert.DoesNotContain(Acknowledged.By(relay), sequence => sequence > original.Position.Sequence);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "FrameConnection");
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeStatusReasonEnum.None, child.GetLocalStatus().Reason);
        Assert.Equal(0, child.Budget.Charged);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_delayed_receive_continuation_checks_the_deadline_even_with_bytes_waiting_before_timer_delivery(int ticks)
    {
        var time = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildReceiveCompletion = async token => await held.HoldAsync().WaitAsync(token),
        });
        var original = child.Position;
        await AwaitReceiveAsync(time);
        var first = time.ArmCount;
        var stale = time.QueueNotification();
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        using (held)
        {
            await held.ReachedAsync();
            time.Advance(DefaultTimeout + TimeSpan.FromTicks(ticks));
            Assert.False(held.HasContinued);
        }

        if (ticks < 0)
        {
            await Eventually.AtAsync(child, later.Position);
            await AwaitReceiveAsync(time, first);
            time.Advance(Tick);
            stale();
            time.Advance(DefaultTimeout - 2 * Tick);
            Assert.Equal(0, time.DeliverDueTimers());
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
            time.Advance(Tick);
            Assert.Equal(1, time.DeliverDueTimers());
            await ExpectLossAsync(child, time, later.Position);
            Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        }
        else
        {
            await ExpectLossAsync(child, time, original);
            stale();
            Assert.Null(child.Set<PieceSchema.Piece>().Get(1L));
            Assert.Equal(LatticeStatusReasonEnum.MasterTimeout, child.GetLocalStatus().Reason);
        }
    }

    [Fact]
    public async Task Complete_fragments_keep_a_large_transaction_alive_for_many_receive_intervals()
    {
        var time = new ControlledTime();
        var complete = 0;
        var advancedAfter = -1;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildTransactionFrame = (_, index) => complete = index + 1,
            BeforeChildReceiveCompletion = _ =>
            {
                // A short socket read alone earns no extra time. Delay at most
                // once after each complete transaction fragment.
                if (complete != advancedAfter)
                {
                    advancedAfter = complete;
                    time.Advance(DefaultTimeout - Tick);
                }

                return ValueTask.CompletedTask;
            },
        });
        await AwaitReceiveAsync(time);
        var write = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: 512_000));
        await Eventually.AtAsync(child, write.Position);
        Assert.True(time.GetTimestamp() > 2 * DefaultTimeout.Ticks);
        Assert.Equal(512_000, child.Set<PieceSchema.Piece>().Get(1L)?.Data?.Length);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("suspension")]
    [InlineData("fault")]
    [InlineData("close")]
    public async Task Local_application_is_outside_the_receive_wait_and_local_fault_or_close_wins(string pause)
    {
        var time = new ControlledTime();
        var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var source = master.Set<PieceSchema.Piece>();
        var original = await source.InsertAsync(PieceSchema.Of(1, 8));
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, 4L * Segment),
            new EngineTestInputs
            {
                SilenceTime = time,
                DisableBackgroundMaintenance = true,
                ObserveChildPressure = pressure => paused.TrySetResult(!pressure.DuringReceive),
                AfterChildApplicationSuspended = () => paused.TrySetResult(true),
            });
        await AwaitReceiveAsync(time);
        var stale = time.QueueNotification();
        using var stopped = pause == "memory" ? LeaveAbout(child, 0, out _) : child.SuspendApplying();
        using var fault = pause == "fault" ? HeldPublication.Arm(child, PublicationPointEnum.BeforePosition) : null;
        var change = await source.InsertAsync(PieceSchema.Of(2, 16));
        Assert.True(await paused.Task.WaitAsync(Bound));
        var waiting = child.Set<PieceSchema.Piece>().GetAsync(2L, new LatticeSession(change.Position)).AsTask();
        time.Advance(3 * DefaultTimeout);
        stale();
        time.DeliverDueTimers();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(original.Position, child.Position);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        if (pause == "close")
        {
            await child.CloseAsync().AsTask().WaitAsync(Bound);
            await ExpectFailureAsync(waiting, LatticeErrorEnum.Unavailable);
            Assert.Equal(LatticeStatusReasonEnum.None, child.GetLocalStatus().Reason);
            Assert.Equal(0, time.LiveTimers);
            return;
        }

        stopped.Dispose();
        if (fault is not null)
        {
            await fault.ReachedAsync();
            fault.Fail();
            await ExpectFailureAsync(waiting, LatticeErrorEnum.Unavailable);
            await child.FollowingTask!.WaitAsync(Bound);
            Assert.Equal(LatticeStatusReasonEnum.Faulted, child.GetLocalStatus().Reason);
            Assert.Equal(0, time.LiveTimers);
            return;
        }

        Assert.True((await waiting.WaitAsync(Bound)).Found);
        Assert.Equal(change.Position, child.Position);
        await AwaitReceiveAsync(time);
    }
}
