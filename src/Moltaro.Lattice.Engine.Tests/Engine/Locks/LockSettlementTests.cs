using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// A local repeat may end before the original publishes. The lock must cover the
// original through settlement, even after the duplicate's inputs have been released.
public sealed class LockSettlementTests
{
    private const string Name = "balance";
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task One_uncertain_attempt_delays_every_release_across_independent_names()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var locks = master.Locks;
            var holders = new List<ILatticeLockHandle>();
            for (var index = 0; index < 64; index++)
            {
                var name = $"ledger:{index}";
                var grant = await locks.TryAcquireExclusiveAsync(name);
                Assert.NotNull(grant);
                holders.Add(grant);
            }

            var original = master.Set("Piece").DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            await EndRepeatAsync(master, time, id, cancel: false);
            var releases = new List<Task>();
            foreach (var holder in holders)
            {
                var name = holder.Name;
                var release = holder.DisposeAsync().AsTask();
                Assert.False(release.IsCompleted);
                Assert.Null(await locks.TryAcquireSharedAsync(name));
                releases.Add(release);
            }

            storage.ReleaseAll();
            await original.WaitAsync(Bound);
            await Task.WhenAll(releases).WaitAsync(Bound);
            for (var index = 0; index < holders.Count; index++)
            {
                await using var next = await locks.TryAcquireExclusiveAsync($"ledger:{index}");
                Assert.NotNull(next);
            }
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Cancelling_a_durable_join_cannot_transfer_exclusive_ownership_before_publication()
    {
        var provider = new ControlledProvider();
        LatticeOperationId id = default;
        await using var master = await DurableMaster.OpenAsync(provider, capture: value => id = value);
        using var commit = new HeldEngineCallback();
        provider.Committing = _ => commit.HoldAsync();
        var edit = await master.Locks.AcquireExclusiveAsync(Name);
        var pieces = master.Set<PieceSchema.Piece>();
        var original = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await commit.ReachedAsync(original);
        Assert.Equal(id, Assert.Single(provider.Commits[^1]));
        using var cancel = new CancellationTokenSource();
        var joined = pieces.InsertAsync(PieceSchema.Of(1, 8), id, cancel.Token).AsTask();
        Assert.False(joined.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined.WaitAsync(Bound));

        var release = edit.DisposeAsync().AsTask();
        var reader = master.Locks.AcquireSharedAsync(Name).AsTask();
        Assert.False(release.IsCompleted);
        Assert.False(reader.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Name));
        Assert.Null(pieces.Get(1L));
        Assert.False(commit.HasContinued);
        commit.Release();

        await using var granted = await reader.WaitAsync(Bound);
        Assert.Equal(8, pieces.Get(1L)!.Name.Length);
        var observed = master.Position;
        await release.WaitAsync(Bound);
        var result = await original.WaitAsync(Bound);
        Assert.Equal(result.Position, observed);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Journal);
    }

    [Fact]
    public async Task Publication_of_an_unrelated_earlier_write_cannot_release_an_uncertain_insert()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var edit = await master.Locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
            var earlier = master.Set("Piece").DeleteAsync(1L).AsTask();
            var first = await storage.NextAsync();
            var pieces = master.Set<PieceSchema.Piece>();
            var insert = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            var insertId = id;
            await TimeOutInsertRepeatAsync(master, time, insertId);

            var release = edit.DisposeAsync().AsTask();
            var reader = master.Locks.AcquireSharedAsync(Name).AsTask();
            first.Release();
            await earlier.WaitAsync(Bound);
            var second = await storage.NextAsync();
            Assert.False(insert.IsCompleted);
            Assert.Null(pieces.Get(2L));
            Assert.False(release.IsCompleted);
            Assert.False(reader.IsCompleted);
            Assert.Null(await master.Locks.TryAcquireSharedAsync(Name));

            second.Release();
            await using var granted = await reader.WaitAsync(Bound);
            Assert.NotNull(pieces.Get(2L));
            var observed = master.Position;
            await release.WaitAsync(Bound);
            var result = await insert.WaitAsync(Bound);
            Assert.Equal(insertId, result.OperationId);
            Assert.Equal(result.Position, observed);
            Assert.Equal(2, storage.Commits.Count);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task An_uncertain_repeat_after_disposal_begins_cannot_extend_the_original_release()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var edit = await master.Locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
            var original = master.Set("Piece").DeleteAsync(1L).AsTask();
            var first = await storage.NextAsync();
            await EndRepeatAsync(master, time, id, cancel: false);
            var release = edit.DisposeAsync().AsTask();
            var reader = master.Locks.AcquireSharedAsync(Name).AsTask();
            Assert.False(release.IsCompleted);
            Assert.False(reader.IsCompleted);

            var pieces = master.Set<PieceSchema.Piece>();
            var later = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            var laterId = id;
            await TimeOutInsertRepeatAsync(master, time, laterId);
            Assert.False(release.IsCompleted);
            Assert.False(reader.IsCompleted);

            first.Release();
            var result = await original.WaitAsync(Bound);
            await storage.NextAsync();
            await release.WaitAsync(Bound);
            var granted = await reader.WaitAsync(Bound);
            Assert.Equal(result.Position, master.Position);
            Assert.False(later.IsCompleted);
            Assert.Null(pieces.Get(2L));
            Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(laterId).AsTask().WaitAsync(Bound)).State);

            storage.ReleaseAll();
            await later.WaitAsync(Bound);
            await granted.DisposeAsync();
            Assert.Equal(2, storage.Commits.Count);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    private static async Task TimeOutInsertRepeatAsync(EngineDatabase master, ControlledTime time, LatticeOperationId id)
    {
        Assert.True(id.IsValid);
        var pieces = master.Set<PieceSchema.Piece>();
        var repeated = pieces.InsertAsync(PieceSchema.Of(2, 8), id).AsTask();
        Assert.False(repeated.IsCompleted);
        time.Advance(JoinTimeout);
        time.DeliverDueTimers();
        var error = await Assert.ThrowsAsync<LatticeException>(() => repeated.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
        Assert.Equal(id, error.OperationId);
        Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
    }

    [Theory]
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
            var edit = await locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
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

    [Theory]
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
            var edit = await locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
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

            time.Advance(new LatticeDatabaseOptions().SlowPeerTimeout - Tick);
            time.DeliverDueTimers();
            Assert.False(release.IsCompleted);
            Assert.False(lost.IsCancellationRequested);
            time.Advance(Tick);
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

    [Fact]
    public async Task A_settled_repeat_does_not_make_an_unrelated_live_write_block_release()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OpenAsync(time, value => id = value, storage, timeout: JoinTimeout);
        try
        {
            var edit = await master.Locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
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
        var repeated = master.Set("Piece").DeleteAsync(1L, id, cancellation.Token).AsTask();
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

        Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
    }
}
