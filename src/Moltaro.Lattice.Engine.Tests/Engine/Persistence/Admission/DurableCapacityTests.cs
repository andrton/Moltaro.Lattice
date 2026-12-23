using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

public sealed class DurableCapacityTests
{
    [Fact]
    public async Task A_full_group_keeps_new_calls_outside_admission_but_allows_a_matching_retry_and_cancellation()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var pieces = master.Set("Piece");
        var retry = pieces.DeleteAsync(1L, ids[0]).AsTask();
        var conflicting = pieces.DeleteAsync(2L, ids[0]).AsTask();

        using var caller = new CancellationTokenSource();
        var cancelled = pieces.DeleteAsync(100L, caller.Token).AsTask();
        var later = pieces.DeleteAsync(101L).AsTask();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
        Assert.Equal(CommitGroup.MaxOperations, ids.Count);
        Assert.False(later.IsCompleted);
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.False(conflicting.IsCompleted);
        Assert.False(held.HasContinued);
        held.Release();

        var results = await Task.WhenAll(writes).WaitAsync(Bound);
        Assert.Equal(results[0], await retry.WaitAsync(Bound));
        await FailureAsync(conflicting, LatticeErrorEnum.OperationConflict, ids[0]);
        // The IDs are read once later has its outcome: it takes its ID when a slot frees, on another thread.
        var laterResult = await later.WaitAsync(Bound);
        Assert.Equal(ids[^1], laterResult.OperationId);
        Assert.Equal(CommitGroup.MaxOperations + 1, ids.Count);
        Assert.Equal(CommitGroup.MaxOperations + 1, provider.Journal.Count);
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Close_or_a_failed_commit_releases_callers_outside_the_group_without_dispatch(bool close)
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var later = master.Set("Piece").DeleteAsync(100L).AsTask();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);

        if (close)
        {
            var closing = master.CloseAsync().AsTask();
            await FailureAsync(later, LatticeErrorEnum.Unavailable, default);
            Assert.False(closing.IsCompleted);
            held.Release();
            await Task.WhenAll(writes).WaitAsync(Bound);
            await closing.WaitAsync(Bound);
            Assert.Equal(CommitGroup.MaxOperations, provider.Journal.Count);
        }
        else
        {
            // Another master has taken the store, so the master cannot settle the outcome and faults.
            provider.Confirming = _ => Task.FromResult(false);
            provider.Committed = () => throw new IOException("Lost confirmation.");
            held.Release();
            await FailureAsync(later, LatticeErrorEnum.Unavailable, default);
            await FailureAsync(writes[0], LatticeErrorEnum.IndeterminateOutcome, ids[0]);
            for (var index = 1; index < writes.Length; index++)
            {
                await FailureAsync(writes[index], LatticeErrorEnum.Unavailable, ids[index]);
            }

            Assert.Single(provider.Journal);
        }

        Assert.Equal(CommitGroup.MaxOperations, ids.Count);
    }

    [Fact]
    public async Task A_slot_freed_after_close_publication_cannot_start_a_waiting_write_before_notification()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        using var notification = new HeldEngineCallback();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = ids.Add,
        }, new EngineTestInputs
        {
            AfterCloseStatePublication = notification.Hold,
            DisableBackgroundMaintenance = true,
        });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var later = master.Set("Piece").DeleteAsync(100L).AsTask();
        var closing = Task.Run(() => master.CloseAsync().AsTask());
        await notification.ReachedAsync(closing);
        held.Release();

        try
        {
            await FailureAsync(later, LatticeErrorEnum.Unavailable, default);
            await Task.WhenAll(writes).WaitAsync(Bound);
            Assert.False(notification.HasContinued);
            Assert.Equal(CommitGroup.MaxOperations, provider.Journal.Count);
            Assert.Equal(CommitGroup.MaxOperations, ids.Count);
        }
        finally
        {
            notification.Release();
        }

        await closing.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_published_fault_takes_precedence_over_cancellation_while_waiting_for_a_slot()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, ids.Add);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        using var caller = new CancellationTokenSource();
        using var timer = new HeldEngineCallback();
        var pieces = master.Set("Piece");
        time.OnNextTimer(timer.Hold);
        var later = Task.Run(() => pieces.DeleteAsync(100L, caller.Token).AsTask());
        await timer.ReachedAsync(later);

        // Another master has taken the store, so the master cannot settle the outcome and faults.
        provider.Confirming = _ => Task.FromResult(false);
        provider.Committed = () => throw new IOException("Lost confirmation.");
        held.Release();
        await FailureAsync(writes[0], LatticeErrorEnum.IndeterminateOutcome, ids[0]);
        for (var index = 1; index < writes.Length; index++)
        {
            await FailureAsync(writes[index], LatticeErrorEnum.Unavailable, ids[index]);
        }

        await caller.CancelAsync();
        Assert.False(timer.HasContinued);
        timer.Release();
        await FailureAsync(later, LatticeErrorEnum.Unavailable, default);
        Assert.Single(provider.Journal);
    }

    [Fact]
    public async Task Waiting_for_room_uses_the_admission_deadline_without_faulting_the_master()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        var timeout = TimeSpan.FromSeconds(1);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = ids.Add,
            OperationAdmissionTimeout = timeout,
        }, new EngineTestInputs { OperationTime = time, DisableBackgroundMaintenance = true });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var later = master.Set("Piece").DeleteAsync(100L).AsTask();
        time.Advance(timeout);
        time.DeliverDueTimers();
        await FailureAsync(later, LatticeErrorEnum.Unavailable, default);
        Assert.False(held.HasContinued);
        held.Release();
        await Task.WhenAll(writes).WaitAsync(Bound);
        Assert.Equal(CommitGroup.MaxOperations, ids.Count);
        Assert.Equal(CommitGroup.MaxOperations, provider.Receipts.Count);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
