using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A Durable master lists the stored ID of a delete while its pages of IDs have room or the budget gives a page; a
// delete it cannot list sets UnlistedSince (docs/design/checkpoint-and-load.md, "Checkpoint"), so a delete needs no
// page and is not refused (docs/decisions/write-admission.md, the amendments of 16 November and 4 December 2026).
// Each test fills the page the master opened with by 1,024 deletes, the last while a read held inside the protection
// (HeldRead) keeps it, with the budget leaving a delete's room and less than a page (LeaveAbout).
public sealed class DeletesSinceTheSavedBaseTests
{
    private const int Mebibyte = 1024 * 1024;

    // The room the budget leaves: a delete's estimate and what it retires, less than a page of IDs.
    private const long Room = 6 * 1024;

    // The 1,024th delete fills the first page; the last entity is the one the delete of each test removes.
    private const long Big = 1;
    private const long Last = UnsavedChanges.PageIds + 1;

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Single_delete_past_a_full_page_of_deleted_IDs_while_a_held_read_keeps_retired_memory_commits_at_once_and_sets_UnlistedSince_to_its_position()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = await StoreAsync(master, bigData: 6 * Mebibyte);
        using var full = LeaveAbout(master, Room, out _);
        using var read = await DeleteAllButTheLastAsync(master);
        var position = master.Position.Sequence;

        var waits = RefusedWriteWait.Begins(master);
        var deleted = await pieces.DeleteAsync(Last).AsTask().WaitAsync(Bound);

        Assert.False(waits.IsCompleted, "The delete waited for the held read.");
        Assert.True(deleted.Changed);
        Assert.Null(pieces.Get(Last));
        Assert.Equal(position + 1, deleted.Position.Sequence);
        Assert.Equal(deleted.Position, master.Position);
        Assert.Equal(0, master.Counters.QueuedWrites);
        Assert.Equal(1, UnsavedPages(master));
        Assert.Equal(deleted.Position.Sequence, master.UnlistedSince);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Single_delete_that_needs_a_page_of_deleted_IDs_with_nothing_left_to_free_commits()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = await StoreAsync(master, bigData: null);
        using var full = LeaveAbout(master, Room, out _);
        using (var read = await DeleteAllButTheLastAsync(master))
        {
            await read.ReleaseAsync();
        }

        master.DrainRetired();

        var deleted = await pieces.DeleteAsync(Last).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Equal(deleted.Position, master.Position);
        Assert.Null(pieces.Get(Last));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Write_batch_that_deletes_past_a_full_page_of_deleted_IDs_while_a_held_read_keeps_retired_memory_commits_at_once_and_sets_UnlistedSince_to_its_position()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = await StoreAsync(master, bigData: null);
        var batch = master.CreateWriteBatch();
        batch.Delete("Piece", Last);
        using var full = LeaveAbout(master, Room, out _);
        using var read = await DeleteAllButTheLastAsync(master);
        var position = master.Position.Sequence;

        var waits = RefusedWriteWait.Begins(master);
        var committed = await batch.CommitAsync().AsTask().WaitAsync(Bound);

        Assert.False(waits.IsCompleted, "The write batch waited for the held read.");
        Assert.True(committed.Changed);
        Assert.Null(pieces.Get(Last));
        Assert.Equal(position + 1, committed.Position.Sequence);
        Assert.Equal(committed.Position, master.Position);
        Assert.Equal(0, master.Counters.QueuedWrites);
        Assert.Equal(1, UnsavedPages(master));
        Assert.Equal(committed.Position.Sequence, master.UnlistedSince);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });
    }

    // A Durable master of four segments and one MiB whose arena keeps no empty segment.
    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = 4L * Segment + Mebibyte, ReservedSegments = 0 },
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
        });

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    // Big, with the data given, and small entities up to Last.
    private static async Task<ILatticeSet<PieceSchema.Piece>> StoreAsync(EngineDatabase master, int? bigData)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        Assert.True((await pieces.InsertAsync(PieceSchema.Of(Big, name: 10, data: bigData)).AsTask().WaitAsync(Bound)).Changed);
        for (var id = Big + 1; id <= Last; id++)
        {
            Assert.True((await pieces.InsertAsync(PieceSchema.Of(id, name: 10)).AsTask().WaitAsync(Bound)).Changed);
        }

        // What the growth of the structures retired is freed now, not between the deletes.
        master.DrainRetired();

        return pieces;
    }

    // Deletes every entity but Big and Last, one at a time, then Big while a held read keeps it: 1,024 deletes,
    // which fill the first page of deleted IDs. The budget never held a second.
    private static async Task<HeldRead> DeleteAllButTheLastAsync(EngineDatabase master)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        for (var id = Big + 1; id < Last; id++)
        {
            Assert.True((await pieces.DeleteAsync(id).AsTask().WaitAsync(Bound)).Changed);
            master.DrainRetired();
        }

        var read = await HeldRead.StartAsync(master, () => pieces.Get(Big)?.Name.Length);
        try
        {
            Assert.True((await pieces.DeleteAsync(Big).AsTask().WaitAsync(Bound)).Changed);
            Assert.Equal(1, UnsavedPages(master));
            return read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }

    // The pages of deleted IDs the instance holds.
    private static int UnsavedPages(EngineDatabase master) =>
        master.InspectHeld().Arrays.Count(array => array.Owner == nameof(UnsavedChanges) && array.ElementType == typeof(long));
}
