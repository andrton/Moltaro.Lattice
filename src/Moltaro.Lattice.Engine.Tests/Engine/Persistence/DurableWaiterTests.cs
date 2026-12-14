using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableWaiterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dependent_can_withdraw_after_its_predecessor_is_excluded_while_an_unrelated_commit_waits(bool batch)
    {
        var provider = new ControlledProvider();
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema),
            new EngineTestInputs { InitialStoredRootId = long.MaxValue, DisableBackgroundMaintenance = true });
        await master.OpenAsync();
        provider.Head = provider.Head with { LastRootId = long.MaxValue };
        var pieces = master.Set<PieceSchema.Piece>();
        using var first = new HeldEngineCallback();
        using var independent = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => first.HoldAsync();
        var blocker = pieces.DeleteAsync(9L).AsTask();
        await first.ReachedAsync(blocker);

        // The insert can prepare, but cannot reserve its durable root ID.
        // Both forms of dependent wait until that reservation fails.
        var insert = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        using var writes = master.CreateWriteBatch();
        if (batch)
        {
            writes.Delete("Piece", 1L);
        }

        var dependent = batch ? writes.CommitAsync(caller.Token).AsTask() : pieces.DeleteAsync(1L, caller.Token).AsTask();
        var other = pieces.DeleteAsync(2L).AsTask();
        provider.Committing = _ => independent.HoldAsync();
        first.Release();
        await blocker.WaitAsync(Bound);
        await independent.ReachedAsync(other);
        Assert.False(dependent.IsCompleted);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dependent.WaitAsync(Bound));
        Assert.False(independent.HasContinued);
        independent.Release();

        var failure = await Assert.ThrowsAsync<LatticeException>(() => insert.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        var result = await other.WaitAsync(Bound);
        Assert.Equal(result.OperationId, Assert.Single(provider.Commits.Last()));
        Assert.Null(pieces.Get(1L));
        Assert.Equal(2, provider.Journal.Count);
    }

    [Fact]
    public async Task An_expired_retry_cannot_join_or_conflict_with_a_commit_already_dispatched()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var retention = TimeSpan.FromTicks(1);
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, time, value => id = value, retention);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var original = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(original);
        time.Advance(retention);
        var matching = pieces.DeleteAsync(1L, LatticeSession.ForRetry(id)).AsTask();
        var different = pieces.DeleteAsync(2L, LatticeSession.ForRetry(id)).AsTask();
        time.AdjustUtc(-retention);
        Assert.False(original.IsCompleted);
        held.Release();

        Assert.Equal(id, (await original.WaitAsync(Bound)).OperationId);
        await FailureAsync(matching, LatticeErrorEnum.OperationExpired, id);
        await FailureAsync(different, LatticeErrorEnum.OperationExpired, id);
        Assert.Single(provider.Journal);
        await master.CloseAsync();
        await using var next = await OpenAsync(provider, time, retention: retention);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(id)).State);
    }

    [Fact]
    public async Task A_retry_waiting_for_its_lookup_and_a_fresh_write_behind_it_stay_unknown_and_the_retry_executes_once()
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);
        var pieces = master.Set("Piece");
        var unused = new LatticeOperationId(master.Position.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        using var lookup = new HeldEngineCallback();
        provider.LookingUp = _ => lookup.HoldAsync();
        var retry = pieces.DeleteAsync(1L, LatticeSession.ForRetry(unused)).AsTask();
        await lookup.ReachedAsync(retry);
        var fresh = pieces.DeleteAsync(2L).AsTask();

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(unused)).State);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(id)).State);
        Assert.Equal(unused, Assert.Single(provider.Lookups));
        Assert.False(lookup.HasContinued);
        lookup.Release();

        var results = await Task.WhenAll(retry, fresh).WaitAsync(Bound);
        Assert.Equal(unused, results[0].OperationId);
        Assert.Equal(id, results[1].OperationId);
        provider.LookingUp = null;
        Assert.Equal(results[0], (await master.GetOperationStatusAsync(unused)).Result);
        Assert.Equal(results[0], await pieces.DeleteAsync(1L, LatticeSession.ForRetry(unused)));
        Assert.Single(provider.Journal, entry => entry.OperationId == unused);
        Assert.Equal(2, provider.Journal.Count);
    }
}
