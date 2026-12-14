using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Writes.ValueWaits.HeldMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches.Waits;

// A write can lose a predecessor while an older one is still waiting for storage.
// Its next turn depends on the earlier admissions across all its entities, even if a
// later write of every one has arrived (docs/design/write-path.md, "A write batch").
public sealed class WithdrawalOrderTests
{
    [Fact]
    public async Task A_batch_woken_by_withdrawal_still_waits_for_the_older_batch_and_precedes_the_younger_one()
    {
        var storage = new HeldPersistence();
        var database = await OpenAsync(storage);
        var accounts = database.Set<UniqueSchema.Account>();

        try
        {
            var first = database.CreateWriteBatch();
            first.Insert(UniqueSchema.Of(1, "one"));
            first.Insert(UniqueSchema.Of(3, "three"));
            var held = first.CommitAsync().AsTask();
            await storage.NextAsync();

            using var cancellation = new CancellationTokenSource();
            var second = database.CreateWriteBatch();
            second.Insert(UniqueSchema.Of(2, "withdrawn"));
            second.Insert(UniqueSchema.Of(4, "four"));
            var withdrawn = second.CommitAsync(cancellation.Token).AsTask();

            var waiting = database.CreateWriteBatch();
            waiting.Insert(UniqueSchema.Of(2, "two"));
            waiting.Replace(UniqueSchema.Of(1, "one", note: "waiting"));
            var woken = waiting.CommitAsync().AsTask();

            var later = database.CreateWriteBatch();
            later.Replace(UniqueSchema.Of(1, "one", note: "later"));
            later.Replace(UniqueSchema.Of(2, "two", note: "later"));
            var last = later.CommitAsync().AsTask();

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound));
            Assert.False(woken.IsCompleted);
            Assert.False(last.IsCompleted);

            storage.ReleaseAll();
            var results = await Task.WhenAll(held, woken, last).WaitAsync(Bound);

            Assert.Equal([1UL, 2UL, 3UL], results.Select(result => PositionSequence.Of(result.Position)));
            Assert.Equal("later", accounts.Get(1L)!.Note);
            Assert.Equal("later", accounts.Get(2L)!.Note);
            Assert.Null(accounts.Get(4L));
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Withdrawing_adjacent_prepared_writes_keeps_the_unique_value_waiter_in_order_with_the_survivors()
    {
        var storage = new HeldPersistence();
        var database = await OpenAsync(storage);
        var accounts = database.Set<UniqueSchema.Account>();

        try
        {
            var held = accounts.InsertAsync(UniqueSchema.Of(1, "held")).AsTask();
            await storage.NextAsync();
            var before = accounts.InsertAsync(UniqueSchema.Of(2, "before")).AsTask();

            using var cancelClaim = new CancellationTokenSource();
            using var cancelNext = new CancellationTokenSource();
            var claim = database.CreateWriteBatch();
            claim.Insert(UniqueSchema.Of(3, "three"));
            claim.Insert(UniqueSchema.Of(4, "taken"));
            var claimant = claim.CommitAsync(cancelClaim.Token).AsTask();
            var next = accounts.InsertAsync(UniqueSchema.Of(5, "next"), cancelNext.Token).AsTask();
            var waiter = accounts.InsertAsync(UniqueSchema.Of(6, "taken")).AsTask();
            var after = accounts.InsertAsync(UniqueSchema.Of(7, "after")).AsTask();

            // The waiter can join the prepared queue only after the claim is released.
            await cancelClaim.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claimant.WaitAsync(Bound));
            await cancelNext.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Bound));
            var last = accounts.InsertAsync(UniqueSchema.Of(8, "last")).AsTask();

            storage.ReleaseAll();
            var results = await Task.WhenAll(held, before, after, waiter, last).WaitAsync(Bound);

            Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL], results.Select(result => PositionSequence.Of(result.Position)));
            Assert.Equal([6L], UniqueSchema.OwnersOf(accounts, "taken"));
            Assert.Null(accounts.Get(3L));
            Assert.Null(accounts.Get(5L));
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task A_memory_refusal_releases_the_waiting_batch_before_a_later_write_of_its_other_entity()
    {
        var storage = new HeldPersistence(holding: false);
        var arena = new ArenaOptions { MemoryLimit = 2L * new ArenaOptions().SegmentSize + Mebibyte };
        var database = await EngineMaster.OpenAsync(UniqueSchema.Schema, new EngineTestInputs { Persistence = storage, Arena = arena });
        var accounts = database.Set<UniqueSchema.Account>();

        try
        {
            // The large insert cannot fit beside the published root, even after the held commit.
            await accounts.InsertAsync(UniqueSchema.Of(1, "one", data: 3 * Mebibyte));
            storage.Hold();
            var held = accounts.InsertAsync(UniqueSchema.Of(2, "two")).AsTask();
            await storage.NextAsync();

            var begins = RefusedWriteWait.Begins(database);
            var large = accounts.InsertAsync(UniqueSchema.Of(3, "large", data: 5 * Mebibyte)).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(begins, large);

            var batch = database.CreateWriteBatch();
            batch.Insert(UniqueSchema.Of(3, "small"));
            batch.Insert(UniqueSchema.Of(4, "four"));
            var waiting = batch.CommitAsync().AsTask();
            var later = accounts.ReplaceAsync(UniqueSchema.Of(4, "four", note: "later")).AsTask();
            Assert.False(waiting.IsCompleted);
            Assert.False(later.IsCompleted);

            storage.ReleaseAll();
            var refusal = await Assert.ThrowsAsync<LatticeException>(() => large.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);

            var results = await Task.WhenAll(held, waiting, later).WaitAsync(Bound);
            Assert.Equal([2UL, 3UL, 4UL], results.Select(result => PositionSequence.Of(result.Position)));
            Assert.Equal("small", accounts.Get(3L)!.Login);
            Assert.Equal("later", accounts.Get(4L)!.Note);
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }
    }
}
