using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.AdvisoryLocks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// A local repeat may end before the original publishes. The lock must cover the
// original through settlement, even after the duplicate's inputs have been released.
public sealed class LockSettlementTests
{
    private const string Name = "balance";
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);

    [Theory(Skip = Planned)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Releasing_after_an_uncertain_repeat_waits_only_for_the_earlier_attempt(bool cancel)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var locks = master.Locks;
            var edit = await locks.AcquireExclusiveAsync(Name);
            var lost = edit.LockLostToken;
            var original = master.Set("Piece").DeleteAsync(1L).AsTask();
            var commit = await storage.NextAsync();
            await EndRepeatAsync(master, time, id, cancel);
            Assert.False(original.IsCompleted);

            var release = edit.DisposeAsync().AsTask();
            var repeatedRelease = edit.DisposeAsync().AsTask();
            Assert.False(release.IsCompleted);
            Assert.False(repeatedRelease.IsCompleted);
            Assert.Null(await locks.TryAcquireSharedAsync(Name));
            var reader = locks.AcquireSharedAsync(Name).AsTask();
            var other = await locks.TryAcquireExclusiveAsync("independent");
            Assert.NotNull(other);
            var later = master.Set("Piece").DeleteAsync(2L).AsTask();
            Assert.False(reader.IsCompleted);

            commit.Release();
            var result = await original.WaitAsync(Bound);
            await storage.NextAsync();
            await Task.WhenAll(release, repeatedRelease).WaitAsync(Bound);
            Assert.False(lost.IsCancellationRequested);
            var granted = await reader.WaitAsync(Bound);
            Assert.Equal(result.Position, master.Position);
            Assert.False(later.IsCompleted);

            storage.ReleaseAll();
            await later.WaitAsync(Bound);
            await granted.DisposeAsync();
            await other.DisposeAsync();
            Assert.Equal(2, storage.Commits.Count);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Theory(Skip = Planned)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bounded_disposal_can_finish_before_settlement_without_exposing_a_conflicting_grant(bool close)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var locks = master.Locks;
            var edit = await locks.AcquireExclusiveAsync(Name);
            var lost = edit.LockLostToken;
            var original = master.Set("Piece").DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            await EndRepeatAsync(master, time, id, cancel: false);

            var release = edit.DisposeAsync().AsTask();
            var reader = locks.AcquireSharedAsync(Name, Bound).AsTask();
            Assert.False(release.IsCompleted);
            Assert.False(reader.IsCompleted);
            if (close)
            {
                var closing = master.CloseAsync().AsTask();
                await release.WaitAsync(Bound);
                Assert.True(lost.IsCancellationRequested);
                var failure = await Assert.ThrowsAsync<LatticeException>(() => reader.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
                Assert.False(original.IsCompleted);
                storage.ReleaseAll();
                await closing.WaitAsync(Bound);
                await original.WaitAsync(Bound);
                return;
            }

            var tick = TimeSpan.FromTicks(1);
            time.Advance(new LatticeDatabaseOptions().SlowPeerTimeout - tick);
            time.DeliverDueTimers();
            Assert.False(release.IsCompleted);
            Assert.False(lost.IsCancellationRequested);
            time.Advance(tick);
            time.DeliverDueTimers();
            await release.WaitAsync(Bound);
            Assert.True(lost.IsCancellationRequested);
            Assert.False(reader.IsCompleted);
            Assert.Null(await locks.TryAcquireSharedAsync(Name));

            storage.ReleaseAll();
            var result = await original.WaitAsync(Bound);
            await using var granted = await reader.WaitAsync(Bound);
            Assert.Equal(result.Position, master.Position);
            Assert.Single(storage.Commits);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact(Skip = Planned)]
    public async Task A_settled_repeat_does_not_make_an_unrelated_live_write_block_release()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var edit = await master.Locks.AcquireExclusiveAsync(Name);
            var original = master.Set("Piece").DeleteAsync(1L).AsTask();
            var commit = await storage.NextAsync();
            await EndRepeatAsync(master, time, id, cancel: false);
            commit.Release();
            await original.WaitAsync(Bound);

            var other = master.Set("Piece").DeleteAsync(2L).AsTask();
            await storage.NextAsync();
            await edit.DisposeAsync().AsTask().WaitAsync(Bound);
            await using var granted = await master.Locks.TryAcquireExclusiveAsync(Name);
            Assert.NotNull(granted);
            Assert.False(other.IsCompleted);

            storage.ReleaseAll();
            await other.WaitAsync(Bound);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    private static async Task EndRepeatAsync(EngineDatabase master, ControlledTime time, LatticeOperationId id, bool cancel)
    {
        Assert.True(id.IsValid);
        using var cancellation = new CancellationTokenSource();
        var repeated = master.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(id), cancellation.Token).AsTask();
        Assert.False(repeated.IsCompleted);
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repeated.WaitAsync(Bound));
        }
        else
        {
            time.Advance(JoinTimeout);
            time.DeliverDueTimers();
            var error = await Assert.ThrowsAsync<LatticeException>(() => repeated.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
            Assert.Equal(id, error.OperationId);
        }

        Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(id)).State);
    }
}
