using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits;

public sealed class DurableDispatchTests
{
    [Fact]
    public async Task An_operation_stays_unknown_until_its_group_commits_and_only_a_confirmed_commit_becomes_visible()
    {
        var id = default(LatticeOperationId);
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, capture: value => id = value);
        var pieces = master.Set<PieceSchema.Piece>();
        var initial = await pieces.InsertAsync(PieceSchema.Of(1, 5));
        using var commit = new HeldEngineCallback();
        provider.Committing = _ => commit.HoldAsync();
        var session = new LatticeSession(initial.Position);
        var write = pieces.ReplaceAsync(PieceSchema.Of(1, 8), session).AsTask();
        await commit.ReachedAsync(write);
        var operation = id;
        Assert.Equal(operation, Assert.Single(provider.Commits[^1]));
        Assert.False(provider.Receipts.ContainsKey(operation));

        var status = await master.GetOperationStatusAsync(operation).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        Assert.Null(status.Result);
        Assert.DoesNotContain(operation, provider.Lookups);
        Assert.Equal(5, pieces.Get(1L)!.Name.Length);
        Assert.Equal(initial.Position, master.Position);
        Assert.Equal(initial.Position, session.MinPosition);
        Assert.False(write.IsCompleted);
        Assert.False(commit.HasContinued);
        commit.Release();

        var result = await write.WaitAsync(Bound);
        Assert.Equal(result.Position, session.MinPosition);
        Assert.Equal(result.Position, master.Position);
        Assert.Equal(8, pieces.Get(1L)!.Name.Length);
        Assert.Equal(result, (await master.GetOperationStatusAsync(operation)).Result);
    }

    // The ID belongs to the generation the master opens with, at 0 s. That generation stops admitting
    // new IDs at 120 s; the retention window of 15 minutes from its start ends at 900 s.
    [Theory]
    [InlineData(60, true)]
    [InlineData(121, true)]
    [InlineData(899, true)]
    [InlineData(900, false)]
    public async Task A_write_cancelled_before_dispatch_stores_nothing_and_a_retry_executes_it_once_until_the_window_from_the_start_of_its_generation_ends(
        int seconds, bool executes)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, time, ids.Add);
        using var held = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => held.HoldAsync();
        var items = master.Set<PieceSchema.Piece>();
        var blocker = items.DeleteAsync(9L).AsTask();
        await held.ReachedAsync(blocker);
        var piece = PieceSchema.Of(1, 4);
        var write = items.InsertAsync(piece, caller.Token).AsTask();
        var id = ids[^1];
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Bound));
        Assert.Equal(caller.Token, error.CancellationToken);
        held.Release();
        await blocker.WaitAsync(Bound);
        Assert.False(provider.Receipts.ContainsKey(id));
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(id)).State);
        await master.CloseAsync();

        time.Advance(TimeSpan.FromSeconds(seconds));
        var retry = LatticeSession.ForRetry(id);
        await using (var next = await OpenAsync(provider, time))
        {
            var repeat = next.Set<PieceSchema.Piece>().InsertAsync(piece, retry).AsTask();
            if (executes)
            {
                var result = await repeat.WaitAsync(Bound);
                Assert.Contains(id, provider.Lookups);
                Assert.Equal(id, result.OperationId);
                Assert.Equal(result, await next.Set<PieceSchema.Piece>().InsertAsync(piece, retry));
                Assert.Single(provider.Journal, entry => entry.OperationId == id);
                return;
            }

            await FailureAsync(repeat, LatticeErrorEnum.OperationExpired, id);
            Assert.Contains(id, provider.Lookups);
            Assert.Null(next.Set<PieceSchema.Piece>().Get(1L));
        }

        // The refusal rests on a saved clock floor: a wall clock set back cannot make the ID usable again.
        time.AdjustUtc(TimeSpan.FromSeconds(-2));
        await using var reversed = await OpenAsync(provider, time);
        await FailureAsync(reversed.Set<PieceSchema.Piece>().InsertAsync(piece, retry).AsTask(),
            LatticeErrorEnum.OperationExpired, id);
        Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == id);
    }

    [Fact]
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
        var conflicting = pieces.DeleteAsync(2L, LatticeSession.ForRetry(id)).AsTask();
        await caller.CancelAsync();
        Assert.False(engine.IsCancellationRequested);
        Assert.False(first.IsCompleted);
        Assert.False(joining.IsCompleted);
        Assert.False(conflicting.IsCompleted);
        Assert.False(held.HasContinued);
        held.Release();

        var result = await first.WaitAsync(Bound);
        Assert.Equal(result, await joining.WaitAsync(Bound));
        Assert.Equal(result.Position, retry.MinPosition);
        await FailureAsync(conflicting, LatticeErrorEnum.OperationConflict, id);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Journal);
    }

    [Fact]
    public async Task A_retry_cancelled_during_its_lookup_never_reaches_storage_while_other_writes_commit()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var commit = new HeldEngineCallback();
        using var lookup = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => commit.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await commit.ReachedAsync(first);
        var unused = new LatticeOperationId(master.Position.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        provider.Committing = null;
        provider.LookingUp = _ => lookup.HoldAsync();
        var second = pieces.DeleteAsync(2L, LatticeSession.ForRetry(unused), caller.Token).AsTask();
        var third = pieces.DeleteAsync(3L).AsTask();
        commit.Release();
        await lookup.ReachedAsync(second);
        await caller.CancelAsync();
        Assert.False(second.IsCompleted);
        lookup.Release();

        await first.WaitAsync(Bound);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.Equal(ids[1], (await third.WaitAsync(Bound)).OperationId);
        Assert.False(provider.Receipts.ContainsKey(unused));
        Assert.Equal([ids[0], ids[1]], provider.Journal.Select(entry => entry.OperationId));
    }

    [Fact]
    public async Task A_write_cancelled_before_its_group_is_dispatched_never_reaches_storage()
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
        Assert.DoesNotContain(id, provider.Commits.SelectMany(group => group));
        Assert.False(provider.Receipts.ContainsKey(id));
        Assert.Single(provider.Journal);
    }

    [Theory]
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

        provider.Committing = HoldCall;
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
