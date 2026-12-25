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
    public async Task Each_short_read_of_one_frame_starts_the_wait_again_so_a_frame_as_slow_as_the_timeout_is_applied(int ticks)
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
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The transaction did not reach the relay.");
        var bytes = TransactionPayload.SingleFrameAt(relay, later.Position).Bytes;
        await link.SendAsync(bytes);
        var waiting = child.WaitForPositionAsync(later.Position, Bound).AsTask();
        await waiting.WaitAsync(Bound);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // Every part of the frame comes a timeout less a tick after the wait for it began, so that the frame takes almost
    // twice the timeout from its first byte to its last.
    [Fact]
    public async Task A_frame_whose_parts_come_less_than_the_timeout_apart_is_applied_although_it_takes_longer_than_the_timeout()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var held = HeldFrames.Start(master.ListenUri!, frame => frame.Kind != FrameKindEnum.Transaction);
        await using var child = await ReplicationNodes.OpenChildAsync(held.Address, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildSocketRead = held.ObserveRead,
        });
        var following = child.FollowingTask!;
        await AwaitReceiveAsync(time);
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.HoldsAsync(() => held.Relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The transaction did not reach the relay.");
        var bytes = TransactionPayload.SingleFrameAt(held.Relay, later.Position).Bytes;
        int[] cuts = [0, Protocol.HeaderSize + Protocol.CheckSize, bytes.Length - 1, bytes.Length];
        Assert.True(cuts[1] < cuts[2]);

        for (var part = 0; part < cuts.Length - 1; part++)
        {
            time.Advance(DefaultTimeout - Tick);
            time.DeliverDueTimers();
            Assert.True(LatticeConnectionStateEnum.Connected == child.GetLocalStatus().Connection,
                $"The child lost its master before part {part + 1} of the frame, a timeout less a tick after the part before.");
            await held.SendAsync(bytes.AsMemory(cuts[part], cuts[part + 1] - cuts[part]), following);
        }

        await child.WaitForPositionAsync(later.Position, Bound).AsTask().WaitAsync(Bound);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    [Theory]
    [InlineData("checksum", -1)]
    [InlineData("checksum", 0)]
    [InlineData("sequence", -1)]
    [InlineData("sequence", 0)]
    public async Task A_malformed_reply_read_in_short_reads_ends_the_link_for_its_own_reason_and_confirms_no_write(string damage, int ticks)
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

        // Each byte read starts the wait again, so the last byte, even at the deadline
        // of the first, is an arrival and the frame's own fault ends the link.
        await link.SendAsync(damaged.Bytes);
        await ExpectFailureAsync(write, LatticeErrorEnum.IndeterminateOutcome);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(original, child.Position);
        var status = child.GetLocalStatus();
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.Unknown, status.Reason);
    }

    [Theory]
    [InlineData("silence")]
    [InlineData("partial frame")]
    [InlineData("partial transaction")]
    public async Task A_stalled_stream_ends_one_timeout_after_its_last_byte_and_retains_only_the_last_whole_change(string stall)
    {
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        var waits = new ControlledTime();
        var reads = 0;
        var afterPrefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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

            // The part of a frame is small enough for one read, so that all of it arrives at one time.
            return [stall == "partial frame" ? new WireFrame(frame.Bytes[..(WireFrame.HeaderSize + Protocol.CheckSize)]) : frame];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs
        {
            SilenceTime = time,
            DeliveryTime = delivery,
            PositionWaitTime = waits,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildReceiveCompletion = _ =>
            {
                Interlocked.Increment(ref reads);
                return ValueTask.CompletedTask;
            },
            BeforeChildSocketRead = () =>
            {
                if (Volatile.Read(ref reads) > 0)
                {
                    afterPrefix.TrySetResult();
                }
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
            // The prefix starts the wait again: the first deadline passes without a loss.
            await afterPrefix.Task.WaitAsync(Bound);
            time.Advance(DefaultTimeout / 2);
            time.DeliverDueTimers();
        }

        if (stall == "partial transaction")
        {
            await AwaitReceiveAsync(time, firstWait);
            time.Advance(DefaultTimeout / 2);
        }

        var local = child.Set<PieceSchema.Piece>();
        using var cancelled = new CancellationTokenSource();
        var waiting = child.WaitForPositionAsync(later.Position).AsTask();
        var cancelling = child.WaitForPositionAsync(later.Position, cancellationToken: cancelled.Token).AsTask();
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
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original.Position);
        var afterTheLoss = child.WaitForPositionAsync(later.Position).AsTask();
        await Eventually.HoldsAsync(() => waits.TimersDueIn(Bound) == 2, "A wait for the position ended with the loss, or has no deadline.");
        waits.Advance(Bound);
        Assert.Equal(2, waits.DeliverDueTimers());
        await ExpectFailureAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
        await ExpectFailureAsync(afterTheLoss, LatticeErrorEnum.SynchronizationTimeout);
        await ExpectFailureAsync(local.InsertAsync(PieceSchema.Of(4, 8)).AsTask(), LatticeErrorEnum.Unavailable);
        Assert.Equal(8, local.Get(1L)?.Name.Length);
        Assert.Null(local.Get(2L));
        Assert.Null(local.Get(3L));
        Assert.NotNull(healthy.Set<PieceSchema.Piece>().Get(3L));
        await relay.ChildEndedAsync();
        await ReplicationNodes.PausesAsync(child, delivery);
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
    public async Task A_delayed_receive_continuation_keeps_the_bytes_in_hand_and_the_next_wait_runs_a_full_timeout(int ticks)
    {
        var time = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildReceiveCompletion = async token => await held.HoldAsync().WaitAsync(token),
        });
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
                // Delay at most once after each complete transaction fragment.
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
        var waiting = child.WaitForPositionAsync(change.Position).AsTask();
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

        await waiting.WaitAsync(Bound);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(2L));
        Assert.Equal(change.Position, child.Position);
        await AwaitReceiveAsync(time);
    }

    // The relay holds the transaction. Once the deadline has ended the receive and before the child decides, the test
    // sends the transaction to the child and waits until all of it is in the child's socket.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bytes_waiting_in_the_system_when_the_deadline_ends_the_receive_are_read_and_with_nothing_waiting_the_child_is_lost(bool waiting)
    {
        var time = new ControlledTime();
        var transaction = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var held = HeldFrames.Start(master.ListenUri!, frame => frame.Kind != FrameKindEnum.Transaction);
        await using var child = await ReplicationNodes.OpenChildAsync(held.Address, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildReceiveDecision = async socket =>
            {
                if (!waiting)
                {
                    return;
                }

                var bytes = await transaction.Task.WaitAsync(Bound);
                await held.SendAsync(bytes);
                await Eventually.HoldsAsync(() => socket.Available >= bytes.Length, "The transaction is not waiting in the child's socket.");
            },
        });
        await AwaitReceiveAsync(time);
        var original = child.Position;
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.HoldsAsync(() => held.Relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The transaction did not reach the relay.");
        transaction.SetResult(TransactionPayload.SingleFrameAt(held.Relay, later.Position).Bytes);

        time.Advance(DefaultTimeout);
        Assert.Equal(1, time.DeliverDueTimers());
        if (!waiting)
        {
            await ExpectLossAsync(child, time, original);
            return;
        }

        await child.WaitForPositionAsync(later.Position, Bound).AsTask().WaitAsync(Bound);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // The application is held before the child admits the transaction; the suspension is the child's own switch.
    [Theory]
    [InlineData("application")]
    [InlineData("suspension")]
    public async Task Local_application_or_a_suspension_held_for_twice_the_timeout_leaves_the_next_wait_its_full_timeout(string pause)
    {
        var time = new ControlledTime();
        using var held = new HeldEngineCallback();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            SilenceTime = time,
            BeforeChildTransactionFrame = pause == "application" ? (_, _) => held.Hold() : null,
            AfterChildApplicationSuspended = () => suspended.TrySetResult(),
            BeforeChildSocketRead = () =>
            {
                if (Volatile.Read(ref resumed))
                {
                    nextWait.TrySetResult();
                }
            },
        });
        await AwaitReceiveAsync(time);
        using var stopped = pause == "suspension" ? child.SuspendApplying() : null;
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await (stopped is null ? held.ReachedAsync() : suspended.Task.WaitAsync(Bound));

        time.Advance(2 * DefaultTimeout);
        time.DeliverDueTimers();
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Volatile.Write(ref resumed, true);
        held.Release();
        stopped?.Dispose();
        await Eventually.AtAsync(child, later.Position);
        await nextWait.Task.WaitAsync(Bound);

        time.Advance(DefaultTimeout - Tick);
        time.DeliverDueTimers();
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, later.Position);
    }
}
