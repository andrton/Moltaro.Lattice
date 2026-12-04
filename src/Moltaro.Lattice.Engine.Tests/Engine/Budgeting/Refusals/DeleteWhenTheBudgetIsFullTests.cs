using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A single delete, one entity in one call, is never refused for memory, so that an application can always
// free memory by deleting. Every ordinary write first reserves its estimate in the budget, a delete too: the
// base of a write unit and one member, 3,328 B (UnitEstimate). A delete that ordinary admission refuses for
// memory goes through the resolution of a refused write (docs/decisions/write-admission.md, "Master writes
// under memory pressure"); refused there too, it takes a reserve the engine keeps for one delete, a part of
// the headroom. The reserve is whole again once the memory that delete freed is released after the reads; a
// delete that finds it taken waits for it, and its token cancels the wait. An insert, a replace, an upsert
// and a partial update never take it, and a write batch, also one of deletes alone, follows ordinary
// admission. A delete of an absent key is a result. Where a refusal of a delete remains, it names what was
// refused and never says that the database cannot hold the entity.
//
// Each test opens TreeSchema on a budget of three segments of 4 MiB and stores small entities. All but one
// test replace one of them once, so that the queue of what is retired has its places, as in any database
// that has replaced or deleted before, and release what the replace retired. Then each test holds a charged
// array that leaves 3,320 B free, 8 under the estimate of a delete (LeaveAbout):
// - A delete of an absent key reports it absent and a delete of a present key commits; once what the delete
//   retired is released, nothing of the entity is left.
// - The first delete of a database that has retired nothing yet commits too, though it needs the first
//   places of the queue of what is retired beside its estimate (RetiredMemory).
// - While a read held inside the protection (HeldRead) keeps what a first delete freed, a second delete
//   waits, which the switch of a refused write tells (RefusedWriteWait), and commits once the read has left.
//   Its token cancels that wait; it then deletes nothing, and a delete after the read has left commits.
// - An insert, a replace, an upsert and a partial update are refused with WriteRejected and Limit Memory.
// - A write batch of deletes is refused for memory as its first delete is added, and the refusal does not
//   say that the database cannot hold the entity.
public sealed class DeleteWhenTheBudgetIsFullTests
{
    private const string ReserveNotImplemented = "The reserve for one delete is not implemented yet.";

    private const long Limit = 3L * Segment;

    [Fact(Skip = ReserveNotImplemented)]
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

    [Fact(Skip = ReserveNotImplemented)]
    public async Task First_delete_of_a_database_that_has_retired_nothing_commits_with_less_free_room_than_its_estimate()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = database.Set("Item");
        await items.InsertAsync(TreeSchema.RecordOf(items, 2L, shape: 1, number: 2)).AsTask().WaitAsync(Bound);
        using var holder = LeaveLessThanADelete(database);

        var deleted = await items.DeleteAsync(2L).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Null(items.Get(2L));
        OwnershipAudit.Expect(database);
        Assert.Equal(0, database.Counters.Arena.LiveBytes);
    }

    [Fact(Skip = ReserveNotImplemented)]
    public async Task Second_delete_waits_while_a_read_holds_what_the_first_delete_freed_and_commits_once_the_read_has_left()
    {
        await using var database = await OpenAsync(Limit, new CountingNativeAllocator(), schema: TreeSchema.Schema);
        var items = await StoreAsync(database, 1L, 2L);
        using var holder = LeaveLessThanADelete(database);
        using var read = await DeleteUnderAHeldReadAsync(database, items);

        var waits = RefusedWriteWait.Begins(database);
        var second = Task.Run(() => items.DeleteAsync(2L).AsTask());

        await Task.WhenAny(waits, second).WaitAsync(Bound);
        Assert.True(waits.IsCompleted, $"The second delete ended without waiting: {EndOf(second)}.");
        Assert.False(second.IsCompleted, "The second delete ended while a read held what the first delete freed.");

        // The read leaves, with the state it found or the absence the first delete left.
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 1L, null });
        Assert.True((await second.WaitAsync(Bound)).Changed);

        Assert.Null(items.Get(1L));
        Assert.Null(items.Get(2L));
        OwnershipAudit.Expect(database);
    }

    [Fact(Skip = ReserveNotImplemented)]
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

        await Task.WhenAny(waits, second).WaitAsync(Bound);
        Assert.True(waits.IsCompleted, $"The second delete ended without waiting: {EndOf(second)}.");
        Assert.False(second.IsCompleted, "The second delete ended while a read held what the first delete freed.");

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

    // How a write that ended went: its exception, or the state of its task.
    private static string EndOf(Task<LatticeWriteResult> write) =>
        write.Exception?.GetBaseException().Message ?? write.Status.ToString();
}
