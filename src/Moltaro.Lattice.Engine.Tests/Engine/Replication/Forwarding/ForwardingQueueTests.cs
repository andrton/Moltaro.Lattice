using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

public sealed class ForwardingQueueTests(ITestOutputHelper output)
{
    // Validate and the default are covered in LatticeDatabaseOptionsTests. Use a
    // separate listener so a one-tick master never has to serve a load.
    [Theory]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public async Task Opening_either_role_accepts_only_positive_slow_peer_timeouts_through_one_day(LatticeRoleEnum role)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var day = TimeSpan.FromDays(1);
        foreach (var timeout in new[] { Tick, Tick + Tick, day - Tick, day })
        {
            await using var node = await LatticeDatabase.OpenAsync(ForRole(timeout)).AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, node.State);
        }

        foreach (var timeout in new[] { -Tick, Timeout.InfiniteTimeSpan, TimeSpan.Zero, day + Tick })
        {
            await ExpectFailureAsync(LatticeDatabase.OpenAsync(ForRole(timeout)).AsTask(), LatticeErrorEnum.InvalidConfiguration);
        }

        LatticeDatabaseOptions ForRole(TimeSpan timeout) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = role,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = role == LatticeRoleEnum.Master ? PieceSchema.Schema : null,
            MasterUri = role == LatticeRoleEnum.Child ? master.ListenUri : null,
            SlowPeerTimeout = timeout,
        };
    }

    [Theory]
    [InlineData("before loops")]
    [InlineData("blocked Applied")]
    [InlineData("late take")]
    public async Task Expiring_queued_calls_removes_only_due_calls_and_preserves_a_later_write(string pause)
    {
        var time = new ControlledTime();
        using var held = new HeldEngineCallback();
        using var token = new CancellationTokenSource();
        var watched = new List<WeakReference>();
        ChildSender? sender = null;
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            DeliveryTime = time,
            BeforeChildFollowing = pause == "before loops" ? held.Hold : null,
            BeforeChildSendAdmission = bytes =>
            {
                if (pause != "before loops" && WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.Applied)
                {
                    held.Hold();
                }
            },
            BeforeChildWriteAdmission = (queue, call) =>
            {
                sender = queue;
                watched.Add(new WeakReference(call));
                watched.Add(call.Request.WatchFirstPayload());
            },
        });

        using (held)
        {
            await held.ReachedAsync();
            var idle = ExpectAtRest(child, allocator).Charged;
            time.Advance(3 * Interval);
            Assert.Equal(0, time.ArmedTimers);
            var pieces = child.Set<PieceSchema.Piece>();
            var due = pieces.InsertAsync(PieceSchema.Of(1, 8), token.Token).AsTask();
            using var cancelling = new CancellationTokenSource();
            var second = pieces.InsertAsync(PieceSchema.Of(2, 8), cancelling.Token).AsTask();
            using var callback = new HeldCancellation(cancelling.Token);
            var cancellation = cancelling.CancelAsync();
            await callback.ReachedAsync();

            var stale = time.QueueNotification();
            var outstanding = child.Budget.Charged - idle;
            Assert.True(outstanding > 0);
            time.Advance(Interval - Tick);
            Assert.Equal(0, time.DeliverDueTimers());
            Assert.False(due.IsCompleted);
            Assert.False(second.IsCompleted);
            var next = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
            var withAll = child.Budget.Charged;
            Assert.Equal(3, sender!.QueuedCount);
            Assert.Equal(1, time.ArmedTimers);

            time.Advance(Tick);
            if (pause == "late take")
            {
                held.Release();
            }
            else
            {
                Assert.Equal(1, time.DeliverDueTimers());
            }

            await ExpectFailureAsync(due, LatticeErrorEnum.Unavailable);
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
            Assert.Equal(cancelling.Token, cancelled.CancellationToken);
            Assert.False(cancellation.IsCompleted);
            callback.Release();
            await cancellation.WaitAsync(Bound);

            if (pause != "late take")
            {
                Assert.False(held.HasContinued);
                Assert.False(next.IsCompleted);
                Assert.Equal(1, sender.QueuedCount);
                Assert.Equal(withAll - outstanding, child.Budget.Charged);
                stale();
                Assert.Equal(1, time.ArmedTimers);
                Assert.False(next.IsCompleted);
                held.Release();
            }

            var result = await next.WaitAsync(Bound);
            Assert.Equal(result.Position, master.Position);
            Assert.Equal(0, sender.QueuedCount);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "A completed write still has a deadline.");
            time.Advance(2 * Interval);
            stale();
            Assert.Equal(0, time.DeliverDueTimers());
            await pieces.InsertAsync(PieceSchema.Of(4, 8)).AsTask().WaitAsync(Bound);
            Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
            Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(3L));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(watched[0].IsAlive);
            Assert.False(watched[1].IsAlive);
            GC.KeepAlive(due);
            GC.KeepAlive(token);
        }
    }

    // The sender reads its clock after it has found its queue empty and before it waits, and the write comes at that
    // reading. The clocks stand still, so no heartbeat of either node wakes the sender later and no deadline ends the write.
    [Fact]
    public async Task A_write_that_comes_between_the_senders_look_at_its_queue_and_its_wait_is_sent_at_once_and_not_with_the_next_heartbeat()
    {
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            ChildSilenceTime = new ControlledTime(),
        });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
            BeforeChildSendAdmission = signs.Sending,
        });
        await signs.CountFromTheLastSendAsync();
        var asked = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        signs.Time.OnNextTimestamp(() => asked.SetResult(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask()));

        // An early notification of the heartbeat's timer makes the sender look, find nothing and wait again.
        var wake = signs.Time.QueueNotification();
        wake();

        var writing = await asked.Task.WaitAsync(Bound);
        await BoundedWait.ForAsync(writing, "The write that came between the look of the sender and its wait");
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
    }

    [Fact]
    public async Task A_sent_batch_expires_from_queue_entry_and_leaves_no_pending_call()
    {
        var time = new ControlledTime();
        using var applied = new HeldEngineCallback();
        using var token = new CancellationTokenSource();
        ChildSender? sender = null;
        WeakReference? watched = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildSendAdmission = bytes =>
            {
                if (WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.Applied)
                {
                    applied.Hold();
                }
            },
            BeforeChildWriteAdmission = (queue, call) =>
            {
                sender = queue;
                watched = new WeakReference(call);
            },
        });

        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8));
        batch.Insert(PieceSchema.Of(2, 8));
        Task writing;
        using (applied)
        {
            await applied.ReachedAsync();
            writing = batch.CommitAsync(token.Token).AsTask();
            time.Advance(Interval / 2);
            Assert.False(applied.HasContinued);
            Assert.Equal(1, sender!.QueuedCount);
        }

        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
            "The master did not answer the batch.");
        Assert.Equal(0, sender.QueuedCount);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(2L));
        time.Advance((Interval / 2) - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(writing.IsCompleted);
        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);

        // A cleared payload would hide a call still registered by correlation id.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(watched!.IsAlive);
        GC.KeepAlive(writing);
        GC.KeepAlive(token);
        GC.KeepAlive(sender);
        GC.KeepAlive(child);
    }

    [Fact]
    public async Task A_stalled_large_send_expires_with_its_followers_and_leaves_another_child_running()
    {
        var time = new ControlledTime();
        using var admission = new HeldEngineCallback();
        var allocator = new CountingNativeAllocator();
        ChildSender? sender = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildSendAdmission = HeldChildLink.HoldAfterFirstSend(admission),
            BeforeChildWriteAdmission = (queue, _) => sender = queue,
        });
        await link.HoldOnceAcknowledgedAsync();
        var idle = ExpectAtRest(child, allocator).Charged;
        using var token = new CancellationTokenSource();
        var pieces = child.Set<PieceSchema.Piece>();
        const int payload = 32 * 1024 * 1024;
        var sending = pieces.InsertAsync(PieceSchema.Of(1, 8, data: payload), token.Token).AsTask();
        long stalled;
        using (admission)
        {
            await link.HeldAsync();
            await admission.ReachedAsync(sending);
            await token.CancelAsync();
            var batch = child.CreateWriteBatch();
            batch.Insert(PieceSchema.Of(2, 8));
            batch.Insert(PieceSchema.Of(3, 8));
            var queued = batch.CommitAsync().AsTask();
            time.Advance(Interval - Tick);
            var later = pieces.InsertAsync(PieceSchema.Of(4, 8)).AsTask();
            Assert.Equal(2, sender!.QueuedCount);
            stalled = child.Budget.Charged;
            Assert.True(stalled > idle + payload);
            Assert.Equal(0, time.DeliverDueTimers());
            Assert.False(sending.IsCompleted);
            time.Advance(Tick);
            Assert.Equal(1, time.DeliverDueTimers());
            await ExpectFailureAsync(sending, LatticeErrorEnum.Unavailable);
            await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
            await ExpectFailureAsync(later, LatticeErrorEnum.Unavailable);
            Assert.False(admission.HasContinued);
        }

        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(0, sender.QueuedCount);
        Assert.Equal(0, time.LiveTimers);
        var settled = ExpectAtRest(child, allocator).Charged;
        output.WriteLine($"Child charge in bytes, idle {idle}, stalled with two queued {stalled}, after expiry {settled}.");
        Assert.True(settled < idle);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        await ExpectFailureAsync(pieces.InsertAsync(PieceSchema.Of(5, 8)).AsTask(), LatticeErrorEnum.Unavailable);

        link.Release();
        await healthy.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(6, 8)).AsTask().WaitAsync(Bound);
        Assert.Equal(6L, Assert.Single(master.Set<PieceSchema.Piece>().Enumerate()).Id);
        Assert.Null(pieces.Get(6L));
    }
}
