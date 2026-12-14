using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableCapacityRaceTests
{
    [Fact]
    public async Task Cancellation_before_a_slot_opens_leaves_it_for_a_retry_even_when_notification_is_blocked()
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, new ControlledTime(), value => id = value);
        using var admission = new HeldEngineCallback();
        provider.Admitting = _ => admission.HoldAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var writes = new List<Task<LatticeWriteResult>> { pieces.DeleteAsync(1L).AsTask() };
        await admission.ReachedAsync(writes[0]);
        for (long key = 2; key < CommitGroup.MaxOperations; key++)
        {
            writes.Add(pieces.DeleteAsync(key).AsTask());
        }

        using var occupant = new CancellationTokenSource();
        const long lastKey = CommitGroup.MaxOperations;
        var withdrawn = pieces.DeleteAsync(lastKey, occupant.Token).AsTask();
        var retryId = id;
        using var caller = new CancellationTokenSource();
        var waiting = pieces.DeleteAsync(lastKey + 1, caller.Token).AsTask();
        var waitingId = id;
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
        Assert.False(waiting.IsCompleted);

        // This later registration holds back notification to the engine.
        // With storage still paused, withdrawal opens exactly one slot.
        using var notification = new HeldEngineCallback();
        using var registration = caller.Token.Register(notification.Hold);
        var cancelling = caller.CancelAsync();
        try
        {
            await notification.ReachedAsync(cancelling);
            await occupant.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound));
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.False(notification.HasContinued);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }

        var retry = pieces.DeleteAsync(lastKey, LatticeSession.ForRetry(retryId)).AsTask();
        var duplicate = pieces.DeleteAsync(lastKey, LatticeSession.ForRetry(retryId)).AsTask();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
        Assert.False(admission.HasContinued);
        admission.Release();

        await Task.WhenAll(writes).WaitAsync(Bound);
        var result = await retry.WaitAsync(Bound);
        Assert.Equal(retryId, result.OperationId);
        Assert.Equal(result, await duplicate.WaitAsync(Bound));
        Assert.DoesNotContain(waitingId, provider.Admissions.SelectMany(group => group));
        Assert.Single(provider.Journal, entry => entry.OperationId == retryId);
        Assert.Equal(CommitGroup.MaxOperations, provider.Journal.Count);
    }
}
