using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class DeliverySendTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_outstanding_delivery_deadline_does_not_keep_the_first_writers_context(bool suppressFlow)
    {
        // A timer of the system holds the context in which it was made; one of a clock of the tests holds none.
        await using var master = await DeliveryMaster.OpenAsync(timeout: ReplicationNodes.BeyondTheBound,
            inputs: new EngineTestInputs { DeliveryTime = TimeProvider.System });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });

        // While the child loads, a write arms no deadline.
        await Acknowledged.FirstAsync(master);
        using var pause = child.SuspendApplying();
        var request = await WriteInRequestAsync(master, suppressFlow);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);

        // A completing write can still have the caller on its stack. Let it unwind
        // before collecting, with the unconfirmed transaction still in the tail.
        await Task.Yield();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(request.IsAlive);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);
        pause.Dispose();
        await child.WaitForPositionAsync(master.Position, Bound).AsTask().WaitAsync(Bound);
    }

    private static async Task<WeakReference> WriteInRequestAsync(EngineDatabase master, bool suppressFlow)
    {
        var value = new object();
        var ambient = new AsyncLocal<object> { Value = value };
        Task writing;
        using (suppressFlow ? ExecutionContext.SuppressFlow() : default)
        {
            writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            Assert.Same(value, ambient.Value);
            Assert.Equal(suppressFlow, ExecutionContext.IsFlowSuppressed());
        }

        await writing.WaitAsync(Bound);
        Assert.Same(value, ambient.Value);
        Assert.False(ExecutionContext.IsFlowSuppressed());
        return new WeakReference(value);
    }

    [Fact]
    public async Task An_idle_peer_outlives_the_default_timeout_but_an_unconfirmed_write_expires_after_thirty_seconds()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { DeliveryTime = time });
        var hello = await Handshake.RecordAsync(master);
        using var peer = await Peer.ConnectAsync(master.ListenUri!);
        await peer.SendAsync(hello.Hello);
        await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await peer.SendAppliedAsync(master.Position.Sequence);
        await Acknowledged.FirstAsync(master);
        await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "A connection stayed busy after the load.");
        time.Advance(TimeSpan.FromMinutes(2));
        time.DeliverDueTimers();

        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);
        time.Advance(TimeSpan.FromSeconds(30) - Tick);
        time.DeliverDueTimers();
        Assert.True(master.Counters.PendingDeliveryBytes > 0);
        time.Advance(Tick);
        time.DeliverDueTimers();
        Assert.Empty(await peer.ReceiveUntilTheEndAsync());
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == 0, "The idle sender kept its history.");
        Assert.Equal(0, master.Counters.PendingDeliveryBytes);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);
    }

    [Fact]
    public async Task A_child_waiting_for_memory_keeps_its_reads_but_cannot_hold_history_beyond_the_deadline()
    {
        var time = new ControlledTime();
        await using var master = await DeliveryMaster.OpenAsync(timeout: Second,
            inputs: new EngineTestInputs { DeliveryTime = time });
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 8));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The relay passes one connection, so the child stays away once its master has given it up.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound, 32L * Block),
            new EngineTestInputs { Time = new StillTime(), ObserveChildPressure = _ => paused.TrySetResult(), DisableBackgroundMaintenance = true });
        await Acknowledged.FirstAsync(master);
        var position = child.Position;
        using var pressure = HeldInventory.LeaveAbout(child, 0, out _);
        await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        await paused.Task.WaitAsync(Bound);
        time.Advance(Second - Tick);
        time.DeliverDueTimers();
        Assert.True(master.Counters.PendingDeliveryBytes > 0);
        time.Advance(Tick);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == 0,
            "The paused child retained blocks beyond the deadline.");
        Inspect(master, 0);
        Assert.Equal(position, child.Position);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(child.Set<PieceSchema.Piece>().Get(2L));
        await pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask().WaitAsync(Bound);
        Inspect(master, 0);
    }

    [Fact]
    public async Task A_stalled_refusal_reply_has_a_deadline_even_without_a_transaction_to_deliver()
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.WriteReply);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Second,
            inputs: new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = held.WaitAsync });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 9)).AsTask();
        using (held)
        {
            await held.EnteredAsync();
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);
            time.Advance(Second);
            time.DeliverDueTimers();
            await held.CancelledAsync();
        }

        var error = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
        Assert.Equal(8, master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_stalled_load_loses_its_capture_on_send_expiry_or_excess_history(bool exceedBytes, int extraTicks)
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.Blocks);
        await using var master = await DeliveryMaster.OpenAsync(limit: 1, timeout: Second, memory: 32L * Block, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = held.WaitAsync,
        });
        var source = master.Set<PieceSchema.Piece>();
        await source.InsertAsync(PieceSchema.Of(1, 8, data: 100_000));
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound), new EngineTestInputs { Time = new StillTime() });
        var opening = child.OpenAsync().AsTask();

        using (held)
        {
            await held.EnteredAsync();
            await ReplyReadAsync(child);
            Assert.Equal(1, master.Counters.ActiveCaptures);
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);
            time.Advance(Second - Tick);
            time.DeliverDueTimers();
            Assert.False(held.Interrupted);
            Assert.Equal(1, master.Counters.ActiveCaptures);

            if (exceedBytes)
            {
                await source.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
                Assert.True(master.Counters.PendingDeliveryBytes > 0);
                await source.InsertAsync(PieceSchema.Of(3, 8)).AsTask().WaitAsync(Bound);
            }
            else
            {
                using var pressure = HeldInventory.LeaveAbout(master, 0, out _);
                time.Advance(Tick + TimeSpan.FromTicks(extraTicks));
                time.DeliverDueTimers();
                await held.CancelledAsync();
            }

            await held.CancelledAsync();
        }

        var error = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The failed load still has a capture.");
        Inspect(master, 0);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);
    }

    [Fact]
    public async Task Progress_during_a_load_gives_the_next_pending_send_a_full_interval()
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.Blocks, () => time.Advance(Second));
        await using var master = await DeliveryMaster.OpenAsync(timeout: 3 * Second,
            inputs: new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = held.WaitAsync });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: 100_000));
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(link.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs { Time = new StillTime() });
        var opening = child.OpenAsync().AsTask();

        using (held)
        {
            await held.EnteredAsync();
            await ReplyReadAsync(child);
            await Eventually.HoldsAsync(() => link.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Blocks && !frame.EndsABody),
                "The first frame of the root did not reach the relay.");
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);

            // The first send started at zero and made progress at one second.
            // At three seconds its original deadline must no longer end the load.
            time.Advance(2 * Second);
            time.DeliverDueTimers();
            Assert.False(held.Interrupted);
            Assert.Equal(1, master.Counters.ActiveCaptures);
            time.Advance(Second - Tick);
            time.DeliverDueTimers();
            Assert.False(held.Interrupted);
            Assert.False(opening.IsCompleted);
            time.Advance(Tick);
            time.DeliverDueTimers();
            await held.CancelledAsync();
        }

        var error = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The expired load still has a capture.");
        Inspect(master, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sending_a_first_frame_and_starting_shutdown_cannot_renew_the_publication_deadline(bool close)
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.Transaction, () => time.Advance(Second));
        await using var master = await DeliveryMaster.OpenAsync(timeout: 3 * Second, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = held.WaitAsync,
        });
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { Time = new StillTime() });
        await Acknowledged.FirstAsync(master);
        var position = child.Position;
        Task? closing = null;

        using (held)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: Block)).AsTask().WaitAsync(Bound);
            await held.EnteredAsync();
            await Eventually.HoldsAsync(() => link.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction && !frame.EndsABody),
                "The first frame was not sent.");
            if (close)
            {
                closing = master.CloseAsync().AsTask();
            }

            time.Advance(2 * Second - Tick);
            time.DeliverDueTimers();
            Assert.False(held.Interrupted);
            time.Advance(Tick);
            time.DeliverDueTimers();
            await held.CancelledAsync();
        }

        await link.ChildEndedAsync();
        Assert.DoesNotContain(link.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(position, child.Position);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(1L));
        await (closing ?? master.CloseAsync().AsTask()).WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);
    }

    [Fact]
    public async Task A_blocked_sender_cannot_pin_the_chain_or_stop_a_healthy_child_under_pressure()
    {
        const int half = Block / 2 + 1;
        const int large = 3 * Block;
        var held = new HeldMasterSend(FrameKindEnum.Transaction);
        var time = new ControlledTime();
        EngineDatabase? listening = null;
        var sentUnderLock = false;
        await using var master = await DeliveryMaster.OpenAsync(limit: 2 * half, memory: 128L * Block, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = (bytes, token) =>
            {
                if (listening!.Parts!.Writes.IsHeldByCurrentThread)
                {
                    Volatile.Write(ref sentUnderLock, true);
                }

                return held.WaitAsync(bytes, token);
            },
        });
        listening = master;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The slow child stays away once its master has given it up: it would load the database again.
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var slow = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Time = new StillTime(),
            AfterMasterLost = () =>
            {
                link.Refusing = true;
                lost.TrySetResult();
            },
        });
        var start = slow.Position;
        var source = master.Set<PieceSchema.Piece>();
        using (held)
        {
            Inspect(master, 1);
            var inspected = false;
            master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, () =>
            {
                Inspect(master, 1, large);
                inspected = true;
            });
            await source.InsertAsync(PieceSchema.Of(1, 8, data: large - DeliveryStreamTests.Small)).AsTask().WaitAsync(Bound);
            Assert.True(inspected);
            await held.EnteredAsync();
            Assert.Equal(large, master.Counters.PendingDeliveryBytes);
            Inspect(master, 1);
            var watched = await MaintenanceStep.RunAfterAdmissionAsync(master, parts =>
                Blocks(parts.Delivery).Select(block => new WeakReference(block.Bytes)).ToArray());
            Assert.True(watched.Length >= 3);

            await using var healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
            for (var id = 2; id <= 4; id++)
            {
                var committed = await source.InsertAsync(PieceSchema.Of(id, 8, data: half - DeliveryStreamTests.Small)).AsTask().WaitAsync(Bound);
                await healthy.WaitForPositionAsync(committed.Position, Bound).AsTask().WaitAsync(Bound);
                Assert.Equal(half - DeliveryStreamTests.Small, healthy.Set<PieceSchema.Piece>().Get((long)id)?.Data?.Length);
                if (id < 4)
                {
                    Assert.Equal(large + (id - 1) * half, master.Counters.PendingDeliveryBytes);
                    Inspect(master, 2);
                }
            }

            await held.CancelledAsync();
            await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes == 0, "The healthy child could not release the tail.");
            Inspect(master, 1);
            using (HeldInventory.LeaveAbout(master, 0, out _))
            {
                Assert.Equal(4, source.Get(4L)?.Count);
                Inspect(master, 1);
            }

            var next = await healthy.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(5, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(master.Position, next.Position);
            Assert.False(Volatile.Read(ref sentUnderLock));
            await healthy.CloseAsync().AsTask().WaitAsync(Bound);
            await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == 0,
                "The blocked sender kept delivery blocks after the last healthy child closed.");
            Inspect(master, 0);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.All(watched, reference => Assert.False(reference.IsAlive));
        }

        await lost.Task.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, slow.State);
        Assert.Equal(start, slow.Position);
        Assert.Null(slow.Set<PieceSchema.Piece>().Get(1L));
        await using var reopened = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        Assert.Equal(master.Position, reopened.Position);
        Assert.NotNull(reopened.Set<PieceSchema.Piece>().Get(5L));
    }

    // A child that has not read its master's reply yet takes a reset of a held load for a master not reached
    // and connects again (Opening.ReplyResetTests), and its second load is not held. Loading: it has read the reply.
    private static Task ReplyReadAsync(ILatticeDatabase child) =>
        Eventually.HoldsAsync(() => child.State == LatticeDatabaseStateEnum.Loading, "The child did not read the reply of its master.");

    private static void Inspect(EngineDatabase master, int cursors, long writing = 0)
    {
        master.WithOwnershipAudit(() =>
        {
            var tail = master.Parts!.Delivery;
            var held = master.InspectHeld();
            Assert.Equal(cursors, tail.CursorCount);
            Check(tail, writing);
            Assert.Equal(tail.CapacityBytes, held.DeliveryCapacityBytes);
            Assert.Equal(tail.MetadataCapacityBytes, held.DeliveryMetadataCapacityBytes);
        });
    }
}
