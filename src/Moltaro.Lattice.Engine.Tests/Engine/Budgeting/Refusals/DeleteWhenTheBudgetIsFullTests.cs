using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A single delete, one entity in one call, is never refused for memory, so that an application can always
// free memory by deleting. Every ordinary write first reserves its estimate in the budget, a delete too: the
// base of a write unit and one member, 3,328 B (UnitEstimate). A delete that ordinary admission refuses for
// memory goes through the resolution of a refused write (docs/decisions/write-admission.md, "Master writes
// under memory pressure"); refused there too, it takes the reserve a master keeps for one delete
// (DeleteReserve) in one more try, on the publishing thread. The reserve is whole again once that delete has
// completed and the memory it freed is released after the reads; a delete that finds it taken waits in its
// resolution for what holds it, and its token cancels the wait. An insert, a replace, an upsert and a partial
// update never take it, nor does a write prepared after the delete, nor a write batch, also one of deletes
// alone. A delete of an absent key is a result. Where a refusal of a delete remains, it names what was
// refused and never says that the database cannot hold the entity.
//
// Each test opens a budget of three segments of 4 MiB and stores small entities: of TreeSchema, which has no
// secondary index, or of Indexed, an entity type with four (ManyIndexesSchema). Most tests replace one of
// them once, so that the queue of what is retired has its places, as in any database that has replaced or
// deleted before, and release what the replace retired. Then each test holds a charged array that leaves
// 3,320 B free, 8 under the estimate of a delete (LeaveAbout):
// - A delete of an absent key reports it absent and a delete of a present key commits; once what the delete
//   retired is released, nothing of the entity is left.
// - The first delete of a database that has retired nothing yet commits too, though it needs the first
//   places of the queue of what is retired beside its estimate (RetiredMemory).
// - A delete whose four indexes make the queue grow twice, from 4 places to 16, commits. The budget then has
//   read above its limit by no more than the bytes part of the reserve, and at rest it is exactly what the
//   instance holds and its headroom (HeldInventory).
// - While a read held inside the protection (HeldRead) keeps what a first delete freed, a second delete
//   waits, which the switch of a refused write tells (RefusedWriteWait), and commits once the read has left.
//   Its token cancels that wait; it then deletes nothing, and a delete after the read has left commits.
// - While a first delete that took the reserve is held in the persistence step of the test (HeldPersistence),
//   a second delete waits for it, as a refused write waits for the writes admitted before it, and commits
//   once the first has completed. Its token cancels that wait; it then deletes nothing, and a delete after
//   the first has completed commits.
// - While a first delete of Indexed that took the reserve is held there, a write batch on another thread is
//   refused for memory as its first delete is added, though what is left of the bytes part would hold it.
// - An insert admitted while a delete waits in its resolution waits unprepared; once the delete has taken the
//   reserve and committed, the insert is refused for memory, though the bytes part would hold it.
// - An insert, a replace, an upsert and a partial update are refused with WriteRejected and Limit Memory.
// - A write batch of deletes is refused for memory as its first delete is added, and the refusal does not
//   say that the database cannot hold the entity.
public sealed class DeleteWhenTheBudgetIsFullTests
{
    private const long Limit = 3L * Segment;

    // Indexed: the key Id and four Int64 fields, each in a secondary index of its own.
    private static readonly LatticeSchema Indexed = ManyIndexesSchema.Of("Indexed", 4);

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Delete_with_less_free_room_than_its_estimate_commits_for_a_present_key_and_reports_an_absent_key_absent()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 2L);
        using var holder = LeaveLessThanADelete(database);

        var absent = await items.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        var present = await items.DeleteAsync(2L).AsTask().WaitAsync(Bound);

        Assert.False(absent.Changed);
        Assert.True(present.Changed);
        Assert.Equal(present.Position, database.Position);
        Assert.Null(items.Get(2L));

        // Once what the delete retired is released, the arena holds nothing of the entity.
        OwnershipAudit.Expect(database);
        Assert.Equal(0, database.Counters.Arena.LiveBytes);
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task First_delete_of_a_database_that_has_retired_nothing_commits_with_less_free_room_than_its_estimate()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = database.Set("Item");
        await items.InsertAsync(TreeSchema.RecordOf(items, 2L, shape: 1, number: 2)).AsTask().WaitAsync(Bound);
        using var holder = LeaveLessThanADelete(database);

        // The premise: the queue of what is retired has no places yet.
        Assert.Equal(0, RetiredPlaces(database));

        var deleted = await items.DeleteAsync(2L).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Null(items.Get(2L));
        OwnershipAudit.Expect(database);
        Assert.Equal(0, database.Counters.Arena.LiveBytes);
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Delete_whose_queue_of_what_is_retired_grows_twice_commits_and_the_budget_reads_above_its_limit_by_no_more_than_the_part_of_the_reserve()
    {
        var allocator = new CountingNativeAllocator();
        await using var database = await OpenAsync(Limit, allocator, schema: Indexed);
        var indexed = database.Set("Indexed");
        await indexed.InsertAsync(ManyIndexesSchema.RecordOf(indexed, 1L, [1, 1, 1, 1])).AsTask().WaitAsync(Bound);
        database.DrainRetired();
        var places = RetiredPlaces(database);
        using var holder = LeaveLessThanADelete(database);
        database.ResetBudgetPeak();

        var deleted = await indexed.DeleteAsync(1L).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Null(indexed.Get(1L));

        // The premise: the queue grew twice, so that two of its rings were charged at once beside the estimate,
        // which together took more than the free room.
        Assert.True(RetiredPlaces(database) >= 4 * places, $"The queue of what is retired grew from {places} places to {RetiredPlaces(database)}, not twice.");
        Assert.InRange(database.InspectHeld().Peak, Limit + 1, Limit + DeleteReserve.Part(Indexed));

        database.ResetBudgetPeak();
        ExpectAtRest(database, allocator);
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Second_delete_waits_while_a_read_holds_what_the_first_delete_freed_and_commits_once_the_read_has_left()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 1L, 2L);
        using var holder = LeaveLessThanADelete(database);
        using var read = await DeleteUnderAHeldReadAsync(database, items);

        var waits = RefusedWriteWait.Begins(database);
        var second = Task.Run(() => items.DeleteAsync(2L).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, second);

        // The read leaves, with the state it found or the absence the first delete left.
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 1L, null });
        Assert.True((await second.WaitAsync(Bound)).Changed);

        Assert.Null(items.Get(1L));
        Assert.Null(items.Get(2L));
        OwnershipAudit.Expect(database);
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Second_delete_cancelled_by_its_token_while_it_waits_ends_cancelled_and_deletes_nothing()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 1L, 2L);
        using var holder = LeaveLessThanADelete(database);
        using var read = await DeleteUnderAHeldReadAsync(database, items);
        var position = database.Position;

        using var cancellation = new CancellationTokenSource();
        var waits = RefusedWriteWait.Begins(database);
        var second = Task.Run(() => items.DeleteAsync(2L, cancellation.Token).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, second);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.NotNull(items.Get(2L));
        Assert.Equal(position, database.Position);
        Assert.Equal(0, database.Counters.QueuedWrites);

        // Once the read has left, the reserve is whole again, and a delete of the same key commits.
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 1L, null });
        Assert.True((await items.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
        Assert.Null(items.Get(2L));
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Second_delete_waits_while_a_first_that_took_the_reserve_is_held_in_the_persistence_step_and_commits_once_the_first_has_completed()
    {
        var storage = new HeldPersistence(holding: false);
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema, persistence: storage);

        try
        {
            var items = await StoreAsync(database, 1L, 2L);
            using var holder = LeaveLessThanADelete(database);
            var first = await DeleteHeldInThePersistenceStepAsync(storage, items, 1L);

            var waits = RefusedWriteWait.Begins(database);
            var second = Task.Run(() => items.DeleteAsync(2L).AsTask());

            await RefusedWriteWait.ExpectWaitingAsync(waits, second);

            storage.ReleaseAll();

            Assert.True((await first.WaitAsync(Bound)).Changed);
            Assert.True((await second.WaitAsync(Bound)).Changed);
            Assert.Null(items.Get(1L));
            Assert.Null(items.Get(2L));
            OwnershipAudit.Expect(database);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Second_delete_cancelled_while_it_waits_for_a_first_held_in_the_persistence_step_ends_cancelled_and_deletes_nothing()
    {
        var storage = new HeldPersistence(holding: false);
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema, persistence: storage);

        try
        {
            var items = await StoreAsync(database, 1L, 2L);
            using var holder = LeaveLessThanADelete(database);
            var first = await DeleteHeldInThePersistenceStepAsync(storage, items, 1L);

            using var cancellation = new CancellationTokenSource();
            var waits = RefusedWriteWait.Begins(database);
            var second = Task.Run(() => items.DeleteAsync(2L, cancellation.Token).AsTask());

            await RefusedWriteWait.ExpectWaitingAsync(waits, second);

            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
            Assert.False(first.IsCompleted, "The first delete, held in the persistence step, completed before the second ended.");
            Assert.Equal(1, database.Counters.QueuedWrites);
            Assert.NotNull(items.Get(2L));

            storage.ReleaseAll();

            Assert.True((await first.WaitAsync(Bound)).Changed);
            Assert.NotNull(items.Get(2L));

            // Once the first delete has completed and what it freed is released, the reserve is whole again.
            Assert.True((await items.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
            Assert.Null(items.Get(2L));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // The bytes part of the reserve is lent to the delete that takes it and to nothing else: a write batch on
    // another thread charges the budget without the lock of the writes, at the free room the delete had.
    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Batch_on_another_thread_while_a_delete_that_took_the_reserve_is_held_in_the_persistence_step_is_refused_for_memory()
    {
        var storage = new HeldPersistence(holding: false);
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: Indexed, persistence: storage);

        try
        {
            var indexed = database.Set("Indexed");
            await indexed.InsertAsync(ManyIndexesSchema.RecordOf(indexed, 1L, [1, 1, 1, 1])).AsTask().WaitAsync(Bound);
            await indexed.InsertAsync(ManyIndexesSchema.RecordOf(indexed, 2L, [2, 2, 2, 2])).AsTask().WaitAsync(Bound);
            database.DrainRetired();
            using var holder = LeaveLessThanADelete(database);
            var delete = await DeleteHeldInThePersistenceStepAsync(storage, indexed, 1L);
            var batch = database.CreateWriteBatch();

            var refused = await Task.Run(() => Assert.Throws<LatticeException>(() => batch.Delete("Indexed", 2L))).WaitAsync(Bound);

            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
            Assert.Equal(0, batch.Count);

            storage.ReleaseAll();

            Assert.True((await delete.WaitAsync(Bound)).Changed);
            Assert.NotNull(indexed.Get(2L));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // The insert catches a reserve left open: it is held back while the delete waits in its resolution, and once
    // the delete has taken the reserve the insert starts in the same hold, on the publishing thread, right after
    // the reserved try (WriteCoordinator, the end of a resolution). Left open, the reserve would admit it: at
    // least 3,536 B of the room it lends are left beside the estimate of the delete, and the insert of a small
    // Item reserves 3,507 B.
    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Insert_held_back_while_a_delete_is_resolved_is_refused_for_memory_once_the_delete_has_taken_the_reserve()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 1L, 2L);
        using var holder = LeaveLessThanADelete(database);
        using var read = await DeleteUnderAHeldReadAsync(database, items);

        var waits = RefusedWriteWait.Begins(database);
        var delete = Task.Run(() => items.DeleteAsync(2L).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, delete);

        // The insert is admitted and waits unprepared behind the delete that is resolved.
        var insert = items.InsertAsync(TreeSchema.RecordOf(items, 3L, shape: 0, number: 3)).AsTask();

        Assert.Equal(2, database.Counters.QueuedWrites);

        Assert.Contains(await read.ReleaseAsync(), new long?[] { 1L, null });

        Assert.True((await delete.WaitAsync(Bound)).Changed);
        await RefusedAsync(insert, LatticeLimitEnum.Memory);
        Assert.Null(items.Get(2L));
        Assert.Null(items.Get(3L));
        Assert.Equal(0, database.Counters.QueuedWrites);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("replace")]
    [InlineData("upsert")]
    [InlineData("partial update")]
    public async Task Write_that_is_not_a_delete_with_less_free_room_than_its_estimate_is_refused_for_memory_and_changes_nothing(string write)
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 2L);
        Assert.True(items.TryGet(2L, out _, out var revision));
        var position = database.Position;
        using var holder = LeaveLessThanADelete(database);

        // Small writes: each needs little more than the estimate of a delete.
        var refused = write switch
        {
            "insert" => items.InsertAsync(TreeSchema.RecordOf(items, 1L, shape: 0, number: 1)).AsTask(),
            "replace" => items.ReplaceAsync(TreeSchema.RecordOf(items, 2L, shape: 0, number: 3)).AsTask(),
            "upsert" => items.UpsertAsync(TreeSchema.RecordOf(items, 2L, shape: 0, number: 3)).AsTask(),
            _ => RenameAsync(items, 2L),
        };

        await RefusedAsync(refused, LatticeLimitEnum.Memory);
        Assert.Equal(position, database.Position);
        Assert.Null(items.Get(1L));
        Assert.True(items.TryGet(2L, out _, out var unchanged));
        Assert.Equal(revision, unchanged);
    }

    [Fact]
    public async Task Batch_of_deletes_beyond_the_free_room_is_refused_for_memory_as_its_first_delete_is_added_and_deletes_nothing()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 1L, 2L);
        var position = database.Position;
        using var holder = LeaveLessThanADelete(database);
        var batch = database.CreateWriteBatch();

        var refused = Assert.Throws<LatticeException>(() => batch.Delete("Item", 1L));

        Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
        Assert.Null(refused.OperationIndex);
        Assert.Equal(0, batch.Count);
        Assert.Equal(position, database.Position);
        Assert.NotNull(items.Get(1L));
        Assert.NotNull(items.Get(2L));
    }

    [Fact]
    public async Task Refusal_of_a_batch_of_deletes_for_memory_does_not_say_that_the_database_cannot_hold_the_entity()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        await StoreAsync(database, 1L);
        using var holder = LeaveLessThanADelete(database);
        var batch = database.CreateWriteBatch();

        var refused = Assert.Throws<LatticeException>(() => batch.Delete("Item", 1L));

        Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
        Assert.Contains("memory", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cannot hold the entity", refused.Message, StringComparison.Ordinal);
    }

    // Stores a small Item of each key and replaces the first once, so that the queue of what is retired has
    // its places, as in a database that has replaced or deleted before. Then it releases what was retired, so
    // that nothing is retired when the test begins and a read the test holds keeps only what the test retires.
    private static async Task<ILatticeSet> StoreAsync(EngineDatabase database, params long[] keys)
    {
        var items = database.Set("Item");

        foreach (var key in keys)
        {
            await items.InsertAsync(TreeSchema.RecordOf(items, key, shape: 1, number: (int)key)).AsTask().WaitAsync(Bound);
        }

        await items.ReplaceAsync(TreeSchema.RecordOf(items, keys[0], shape: 1, number: 100)).AsTask().WaitAsync(Bound);
        database.DrainRetired();

        return items;
    }

    // Starts a delete of the key while the persistence step holds every commit, and returns it once its commit is
    // held: the delete has been prepared, beside less free room than its estimate with the reserve, and waits in
    // the persistence step.
    private static async Task<Task<LatticeWriteResult>> DeleteHeldInThePersistenceStepAsync(HeldPersistence storage, ILatticeSet set, long key)
    {
        storage.Hold();

        var delete = set.DeleteAsync(key).AsTask();
        var held = storage.NextAsync();

        await Task.WhenAny(held, delete).WaitAsync(Bound);

        Assert.False(delete.IsCompleted, $"The delete ended before the persistence step held it: {delete.Exception?.InnerException?.Message}");
        await held;

        return delete;
    }

    // The places of the ring of the queue of what is retired, as the queue reports its array.
    private static int RetiredPlaces(EngineDatabase database) =>
        database.InspectHeld().Arrays.Where(array => array.Owner == "RetiredQueue").Select(array => array.Length).DefaultIfEmpty(0).Max();

    // Holds a charged array that leaves 3,320 B to 3,327 B free: less than the estimate of a delete, 3,328 B,
    // so that ordinary admission refuses every write.
    private static IDisposable LeaveLessThanADelete(EngineDatabase database) => LeaveAbout(database, UnitEstimate(1) - 8, out _);

    // Holds a read of entity 1 inside the protection, then deletes entity 1 with less free room than the
    // estimate of a delete: the delete takes the reserve, and the read keeps what it freed retired.
    private static async Task<HeldRead> DeleteUnderAHeldReadAsync(EngineDatabase database, ILatticeSet items)
    {
        var read = await HeldRead.StartAsync(database, () => items.Get(1L)?.Get<long>("Id"));

        try
        {
            var first = await Task.Run(() => items.DeleteAsync(1L).AsTask()).WaitAsync(Bound);

            Assert.True(first.Changed);
            Assert.True(database.Counters.Arena.RetiredBytes > 0, "What the first delete freed was released while a read held it.");

            return read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }

    // A partial update that renames the entity of the key.
    private static Task<LatticeWriteResult> RenameAsync(ILatticeSet items, long key)
    {
        var update = items.CreateUpdate(key);
        update.Assign("Name", "renamed");

        return update.CommitAsync().AsTask();
    }
}
