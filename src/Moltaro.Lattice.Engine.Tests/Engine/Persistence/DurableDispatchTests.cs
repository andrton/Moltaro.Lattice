using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableDispatchTests
{
    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Only_confirmed_admission_is_pending_and_only_confirmed_commit_becomes_visible()
    {
        var id = default(LatticeOperationId);
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, capture: value => id = value);
        var pieces = master.Set<PieceSchema.Piece>();
        var initial = await pieces.InsertAsync(PieceSchema.Of(1, 5));
        using var admission = new HeldEngineCallback();
        using var commit = new HeldEngineCallback();
        provider.Admitting = _ => admission.HoldAsync();
        provider.Committing = _ => commit.HoldAsync();
        var session = new LatticeSession(initial.Position);
        var write = pieces.ReplaceAsync(PieceSchema.Of(1, 8), session).AsTask();
        await admission.ReachedAsync(write);
        var operation = id;
        Assert.False(provider.Receipts.ContainsKey(operation));
        Assert.Single(provider.Commits);
        await CheckWhileHeldAsync(LatticeOperationStateEnum.Unknown);
        admission.Release();

        await commit.ReachedAsync(write);
        Assert.Equal(LatticeOperationStateEnum.Pending, provider.Receipts[operation].State);
        await CheckWhileHeldAsync(LatticeOperationStateEnum.Pending);
        Assert.False(commit.HasContinued);
        commit.Release();

        var result = await write.WaitAsync(Bound);
        Assert.Equal(result.Position, session.MinPosition);
        Assert.Equal(result.Position, master.Position);
        Assert.Equal(8, pieces.Get(1L)!.Name.Length);
        Assert.Equal(result, (await master.GetOperationStatusAsync(operation)).Result);

        async Task CheckWhileHeldAsync(LatticeOperationStateEnum state)
        {
            var status = await master.GetOperationStatusAsync(operation).AsTask().WaitAsync(Bound);
            Assert.Equal(state, status.State);
            Assert.Null(status.Result);
            Assert.DoesNotContain(operation, provider.Lookups);
            Assert.Equal(5, pieces.Get(1L)!.Name.Length);
            Assert.Equal(initial.Position, master.Position);
            Assert.Equal(initial.Position, session.MinPosition);
            Assert.False(write.IsCompleted);
        }
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_cancelled_admission_settles_before_cancellation_and_only_an_explicit_matching_retry_can_resume_it()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, time, value => id = value);
        using var held = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        var engine = default(CancellationToken);
        provider.Admitting = token =>
        {
            engine = token;
            return held.HoldAsync();
        };

        var piece = PieceSchema.Of(1, 4);
        var write = master.Set<PieceSchema.Piece>().InsertAsync(piece, caller.Token).AsTask();
        await held.ReachedAsync(write);
        await caller.CancelAsync();
        Assert.False(engine.IsCancellationRequested);
        Assert.False(write.IsCompleted);
        held.Release();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Bound));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(id)).State);
        var admission = provider.Receipts[id].Admission;
        Assert.Empty(provider.Commits);
        await master.CloseAsync();

        time.Advance(TimeSpan.FromMinutes(3));
        await using var next = await OpenAsync(provider, time);
        var items = next.Set<PieceSchema.Piece>();
        Assert.Null(items.Get(1L));
        Assert.Equal(LatticeOperationStateEnum.Pending, (await next.GetOperationStatusAsync(id)).State);
        var retry = LatticeSession.ForRetry(id);
        await FailureAsync(items.InsertAsync(PieceSchema.Of(1, 5), retry).AsTask(), LatticeErrorEnum.OperationConflict, id);
        Assert.Empty(provider.Commits);
        Assert.Equal(id, (await items.InsertAsync(piece, retry)).OperationId);
        Assert.Equal(admission, provider.Receipts[id].Admission);
        Assert.Single(provider.Journal);
        Assert.Contains(id, provider.Lookups);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_duplicate_can_stop_waiting_without_interrupting_a_dispatched_write_or_another_join()
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);
        using var held = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var engine = default(CancellationToken);
        provider.Committing = token =>
        {
            engine = token;
            return held.HoldAsync();
        };

        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L, caller.Token).AsTask();
        await held.ReachedAsync(first);
        var retry = LatticeSession.ForRetry(id);
        var joining = pieces.DeleteAsync(1L, retry).AsTask();
        var leaving = pieces.DeleteAsync(1L, LatticeSession.ForRetry(id), waiter.Token).AsTask();
        await waiter.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.WaitAsync(Bound));
        await FailureAsync(pieces.DeleteAsync(2L, LatticeSession.ForRetry(id)).AsTask(), LatticeErrorEnum.OperationConflict, id);
        await caller.CancelAsync();
        Assert.False(engine.IsCancellationRequested);
        Assert.False(first.IsCompleted);
        Assert.False(joining.IsCompleted);
        Assert.False(held.HasContinued);
        held.Release();

        var result = await first.WaitAsync(Bound);
        Assert.Equal(result, await joining.WaitAsync(Bound));
        Assert.Equal(result.Position, retry.MinPosition);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Journal);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_group_settles_every_admission_but_only_dispatches_the_uncancelled_requests()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var commit = new HeldEngineCallback();
        using var admission = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => commit.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await commit.ReachedAsync(first);
        provider.Admitting = _ => admission.HoldAsync();
        var second = pieces.DeleteAsync(2L, caller.Token).AsTask();
        var third = pieces.DeleteAsync(3L).AsTask();
        commit.Release();
        await admission.ReachedAsync(second);
        Assert.Equal(ids.Skip(1), provider.Admissions.Last());
        await caller.CancelAsync();
        Assert.False(second.IsCompleted);
        admission.Release();

        await first.WaitAsync(Bound);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.Equal(ids[2], (await third.WaitAsync(Bound)).OperationId);
        Assert.Equal(LatticeOperationStateEnum.Pending, provider.Receipts[ids[1]].State);
        Assert.Equal([ids[0], ids[2]], provider.Journal.Select(entry => entry.OperationId));
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_write_cancelled_before_the_provider_can_take_its_admission_never_reaches_storage()
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);
        using var held = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(first);
        var cancelled = pieces.DeleteAsync(2L, caller.Token).AsTask();
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
        Assert.False(held.HasContinued);
        held.Release();
        await first.WaitAsync(Bound);
        Assert.DoesNotContain(id, provider.Admissions.SelectMany(group => group));
        Assert.Single(provider.Journal);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(nameof(ControlledProvider.Admitting))]
    [InlineData(nameof(ControlledProvider.Committing))]
    [InlineData(nameof(ControlledProvider.LookingUp))]
    public async Task Even_synchronous_provider_work_leaves_the_write_lock_available(string stage)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        using var held = new HeldEngineCallback();
        Task HoldCall(CancellationToken token)
        {
            held.Hold();
            return Task.CompletedTask;
        }

        var pieces = master.Set<PieceSchema.Piece>();
        if (stage == nameof(ControlledProvider.LookingUp))
        {
            var result = await pieces.DeleteAsync(1L);
            provider.LookingUp = HoldCall;
            var lookup = Task.Run(() => master.GetOperationStatusAsync(result.OperationId).AsTask());
            await CheckWhileHeldAsync(lookup, 1);
            Assert.Equal(result, (await lookup.WaitAsync(Bound)).Result);
            return;
        }

        if (stage == nameof(ControlledProvider.Admitting))
        {
            provider.Admitting = HoldCall;
        }
        else
        {
            provider.Committing = HoldCall;
        }

        var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        await CheckWhileHeldAsync(write, 0);
        Assert.True((await write.WaitAsync(Bound)).Changed);

        async Task CheckWhileHeldAsync(Task operation, long published)
        {
            await held.ReachedAsync(operation);
            // Sampling arena counters requires the same lock as publication.
            var counters = await Task.Run(() => master.Counters).WaitAsync(Bound);
            Assert.Equal(published, counters.PublishedSequence);
            Assert.Null(pieces.Get(1L));
            Assert.False(held.HasContinued);
            held.Release();
        }
    }
}
