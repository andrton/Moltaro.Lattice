using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

public sealed class MaintenanceFailureTests
{
    [Theory]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public async Task A_stopped_worker_outside_the_step_preserves_service_and_close_reports_the_original_failure(LatticeRoleEnum role)
    {
        var attempts = 0;
        var allocator = new CountingNativeAllocator();
        var cause = new InvalidOperationException("Private worker detail");
        var inputs = new EngineTestInputs
        {
            Allocator = allocator,
            BeforeMaintenanceWait = _ =>
            {
                Interlocked.Increment(ref attempts);
                throw cause;
            },
        };
        await using var upstream = role == LatticeRoleEnum.Child ? await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema) : null;
        var node = upstream is null
            ? await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, inputs)
            : await ReplicationNodes.OpenChildAsync(upstream.ListenUri!, inputs);
        Exception? closing;
        try
        {
            await Eventually.HoldsAsync(() => node.GetLocalStatus().MaintenanceFailure == LatticeMaintenanceFailureEnum.StoppedBeforeMutation,
                "The stopped worker was not reported.");
            var status = node.GetLocalStatus();
            Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
            Assert.Equal(LatticeStatusReasonEnum.None, status.Reason);
            Assert.Equal(upstream is null ? LatticeConnectionStateEnum.NotApplicable : LatticeConnectionStateEnum.Connected, status.Connection);
            var pieces = node.Set<PieceSchema.Piece>();
            var write = await pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(write.Position, node.Position);
            Assert.NotNull(pieces.Get(1L));
            await using var witness = await ReplicationNodes.OpenChildAsync((upstream ?? node).ListenUri!);
            Assert.NotNull(witness.Set<PieceSchema.Piece>().Get(1L));
        }
        finally
        {
            closing = await Record.ExceptionAsync(() => node.CloseAsync().AsTask().WaitAsync(Bound));
        }

        Assert.Same(cause, closing);
        Assert.Equal(1, attempts);
        allocator.ExpectEverythingReturned();
        Inactive(node, role, LatticeDatabaseStateEnum.Closed, LatticeMaintenanceFailureEnum.StoppedBeforeMutation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_master_fault_during_reclamation_settles_writes_by_dispatch_even_if_persistence_later_succeeds(bool forwarded)
    {
        var storage = new HeldPersistence(holding: false);
        using var trial = new FailedReclamation();
        var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, trial.Inputs(storage));
        try
        {
            await using var relay = FrameRelay.Start(master.ListenUri!);
            await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
            await trial.PrepareAsync(master, master);
            await child.WaitForPositionAsync(master.Position, Bound).AsTask().WaitAsync(Bound);
            var published = master.Position;
            var clock = master.Parts!.Clock;
            var pieces = master.Set<PieceSchema.Piece>();
            storage.Hold();
            var active = (forwarded ? child : master).Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await storage.NextAsync();
            var waiting = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
            Assert.Equal(2, master.GetLocalStatus().QueuedWrites);
            await trial.FaultAsync(master, LatticeRoleEnum.Master);
            storage.ReleaseAll();
            await ExpectFailureAsync(active, LatticeErrorEnum.IndeterminateOutcome);
            await ExpectFailureAsync(waiting, LatticeErrorEnum.Unavailable);
            await child.FollowingTask!.WaitAsync(Bound);
            Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
            Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, child.GetLocalStatus().Reason);
            Assert.Equal(published, child.Position);
            Assert.Equal(published, clock.Position);
            Assert.Equal(3, storage.Commits.Count);
            await trial.CloseAsync(master, LatticeRoleEnum.Master);
        }
        finally
        {
            storage.ReleaseAll();
            await trial.FinishAsync(master);
        }
    }

    [Fact]
    public async Task A_prepared_write_cancelled_right_after_the_mark_of_a_failed_step_leaves_its_storage_to_the_close()
    {
        var storage = new HeldPersistence(holding: false);
        var allocator = new CountingNativeAllocator();
        var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Allocator = allocator, Persistence = storage });
        try
        {
            var parts = master.Parts!;
            var pieces = master.Set<PieceSchema.Piece>();
            using var cancellation = new CancellationTokenSource();
            storage.Hold();
            var dispatched = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await storage.NextAsync();
            var cancelled = pieces.InsertAsync(PieceSchema.Of(2, 8), cancellation.Token).AsTask();
            var waiting = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();

            long prepared;
            lock (parts.Writes)
            {
                prepared = parts.Arena.Counters.PreparedBytes;
                parts.Epochs.Lifecycle.FaultStorage(maintenance: true);
            }

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
            var afterCancellation = parts.Arena.Counters.PreparedBytes;
            var stillWaits = !waiting.IsCompleted;

            // Before what is asserted: until then the waiting write keeps the close from ending.
            parts.Coordinator.FinishMaintenanceFault();
            await ExpectFailureAsync(waiting, LatticeErrorEnum.Unavailable);
            Assert.True(stillWaits, "The waiting write ended before the end of the writes.");
            Assert.NotEqual(0, prepared);
            Assert.Equal(prepared, afterCancellation);
            Assert.Equal(prepared, parts.Arena.Counters.PreparedBytes);
            storage.ReleaseAll();
            await ExpectFailureAsync(dispatched, LatticeErrorEnum.IndeterminateOutcome);
        }
        finally
        {
            storage.ReleaseAll();
            await master.CloseAsync().AsTask().WaitAsync(Bound);
        }

        allocator.ExpectEverythingReturned();
    }

    [Fact]
    public async Task A_master_fault_ends_resolution_and_the_writes_behind_it_before_the_protected_view_returns()
    {
        const long limit = 12L * 1024 * 1024;
        using var trial = new FailedReclamation();
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MemoryLimit = limit,
        }, trial.Inputs());
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(7, 8));

            // Keep the chunked deletion alive through both pressure attempts.
            // The newer view in the trial also holds the following replacement.
            using var older = await HeldRead.StartAsync(master, () => pieces.Get(7L)?.Id);
            await trial.PrepareAsync(master, master);
            await pieces.ReplaceAsync(PieceSchema.Of(7, 9));
            using var held = master.HoldBudgetBacking(checked((int)(limit - master.Budget.Charged - 64)));
            var waits = RefusedWriteWait.Begins(master);
            var resolving = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, resolving);
            var chained = pieces.UpsertAsync(PieceSchema.Of(2, 9)).AsTask();
            var deferred = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
            Assert.Equal(3, master.GetLocalStatus().QueuedWrites);

            // Reclamation can start on the deletion. The resolving write still
            // needs the newer view to leave before it could safely try again.
            Assert.Equal(7L, await older.ReleaseAsync());
            Assert.False(resolving.IsCompleted);
            await trial.FaultAsync(master, LatticeRoleEnum.Master);
            await ExpectFailureAsync(resolving, LatticeErrorEnum.Unavailable);
            await ExpectFailureAsync(chained, LatticeErrorEnum.Unavailable);
            await ExpectFailureAsync(deferred, LatticeErrorEnum.Unavailable);
            held.Dispose();
            await trial.CloseAsync(master, LatticeRoleEnum.Master);
        }
        finally
        {
            await trial.FinishAsync(master);
        }
    }

    [Fact]
    public async Task A_child_fault_ends_suspended_application_and_distinguishes_confirmed_possible_and_unsent_writes()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime(), Persistence = storage });
        using var trial = new FailedReclamation();
        using var sender = new HeldEngineCallback();
        var time = new ControlledTime();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, trial.Inputs(time: time, send: bytes =>
        {
            if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.CorrelationId == 3))
            {
                sender.Hold();
            }
        }, suspended: () => suspended.TrySetResult()));
        try
        {
            await trial.PrepareAsync(master, child);
            var applied = child.Position;
            var clock = child.Parts!.Clock;
            var pieces = child.Set<PieceSchema.Piece>();
            using var paused = child.SuspendApplying();
            var confirmed = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The child did not wait for the confirmed commit.");
            await suspended.Task.WaitAsync(Bound);
            var committed = master.Position;
            storage.Hold();
            var possible = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
            await storage.NextAsync();
            var taken = pieces.InsertAsync(PieceSchema.Of(4, 8)).AsTask();
            await sender.ReachedAsync(taken);
            var queued = pieces.InsertAsync(PieceSchema.Of(5, 8)).AsTask();
            Assert.Equal(1, child.GetLocalStatus().QueuedWrites);
            await trial.FaultAsync(child, LatticeRoleEnum.Child);
            Assert.False(sender.HasContinued);
            sender.Release();
            await ReplicationStatusTests.ExpectCommittedAsync(confirmed, committed, "fault");
            await ExpectFailureAsync(possible, LatticeErrorEnum.IndeterminateOutcome);
            await ExpectFailureAsync(taken, LatticeErrorEnum.Unavailable);
            await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
            await child.FollowingTask!.WaitAsync(Bound);
            Assert.Equal(applied, clock.Position);
            storage.ReleaseAll();
            await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(3L) is not null,
                "The dispatched write on the healthy master did not complete.");
            Assert.Null(master.Set<PieceSchema.Piece>().Get(4L));
            Assert.Null(master.Set<PieceSchema.Piece>().Get(5L));
            await trial.CloseAsync(child, LatticeRoleEnum.Child);
        }
        finally
        {
            sender.Release();
            storage.ReleaseAll();
            await trial.FinishAsync(child);
        }
    }

    [Fact]
    public async Task A_child_returning_from_a_pressure_pause_must_not_resume_uncertain_reclamation_or_apply_the_waiting_change()
    {
        const long limit = 12L * 1024 * 1024;
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pressure = new HeldEngineCallback();
        using var trial = new FailedReclamation();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, limit),
            trial.Inputs(pressure: pressure.Hold, suspended: () => suspended.TrySetResult()));
        try
        {
            await trial.PrepareAsync(master, child);
            var parts = child.Parts!;
            var applied = child.Position;
            var handles = parts.Roots.Count;
            using var pause = child.SuspendApplying();
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
            await suspended.Task.WaitAsync(Bound);
            using var held = child.HoldBudgetBacking(checked((int)(limit - child.Budget.Charged - 64)));
            pause.Dispose();
            await pressure.ReachedAsync();
            Assert.Equal(LatticeStatusReasonEnum.Memory, child.GetLocalStatus().Reason);
            await trial.FaultAsync(child, LatticeRoleEnum.Child);
            Assert.False(pressure.HasContinued);
            held.Dispose();
            pressure.Release();
            await child.FollowingTask!.WaitAsync(Bound);
            Assert.Equal(applied, parts.Clock.Position);
            Assert.Equal(handles, parts.Roots.Count);
            Assert.Equal(LatticeStatusReasonEnum.Faulted, child.GetLocalStatus().Reason);
            await trial.CloseAsync(child, LatticeRoleEnum.Child);
        }
        finally
        {
            pressure.Release();
            await trial.FinishAsync(child);
        }
    }

    [Fact]
    public async Task A_deferred_cursor_recovers_and_close_cancellation_does_not_report_a_worker_failure()
    {
        var attempts = 0;
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new HeldEngineCallback();
        var inputs = new EngineTestInputs
        {
            BeforeRootReclamationAllocation = () =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    deferred.TrySetResult();
                    throw new OutOfMemoryException();
                }
            },
            BeforeMaintenanceWait = token =>
            {
                if (Volatile.Read(ref attempts) >= 2)
                {
                    hold.Hold();
                    token.ThrowIfCancellationRequested();
                }
            },
        };
        await using var node = await EngineMaster.OpenAsync(PieceSchema.Schema, inputs);
        using (hold)
        {
            var pieces = node.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 8));
            await pieces.DeleteAsync(1L);
            await deferred.Task.WaitAsync(Bound);
            await hold.ReachedAsync();
            Assert.Equal(0, node.Counters.RootEntries);
            Assert.Equal(LatticeMaintenanceFailureEnum.None, node.GetLocalStatus().MaintenanceFailure);
            var closing = node.CloseAsync().AsTask();
            Assert.False(hold.HasContinued);
            hold.Release();
            await closing.WaitAsync(Bound);
        }

        Inactive(node, LatticeRoleEnum.Master, LatticeDatabaseStateEnum.Closed);
    }
}
