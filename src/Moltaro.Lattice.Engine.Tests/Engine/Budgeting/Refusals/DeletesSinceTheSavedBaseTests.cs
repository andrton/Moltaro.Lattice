using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A Durable master records the stored ID of every root it deletes until a checkpoint saves the base without it
// (UnsavedChanges, docs/design/checkpoint-and-load.md, "Checkpoint"), in pages of 1,024 IDs charged to the
// budget. A write that deletes is refused for memory only as any write is: when it does not fit beside the
// stored data after the resolution of a refused write, and a single delete never is (docs/decisions/
// write-admission.md, the amendments of 16 November and 4 December 2026). Each test stores 1,025 entities and
// holds a charged array that leaves the room of a delete and less than a page (LeaveAbout), then deletes 1,024
// of them one at a time, so that the page the master opened with is full and the next delete needs another:
// - While a read held inside the protection (HeldRead) keeps the 1,024th, an entity of 6 MiB, a single delete
//   waits for the read, which the switch of a refused write tells (RefusedWriteWait), and commits once the read
//   has left and what it kept is freed. The arena keeps no empty segment (ArenaOptions.ReservedSegments).
// - With nothing left to free, a single delete commits all the same.
// - A write batch that deletes, made before the budget was full, waits for the read that keeps the 1,024th, a
//   small entity, and is then WriteRejected with Limit Memory; it leaves nothing behind: the entity, the
//   position, the journal, the pages and the charge are as they were, and no write is admitted.
// No checkpoint runs: background maintenance is off. Every wait is bounded. The tests state the rule and are
// skipped until Q93 of docs/work/open-questions.md is resolved.
public sealed class DeletesSinceTheSavedBaseTests
{
    private const string NotRoutedYet =
        "A refusal of the record of deleted IDs or of the journal buffer when a group is encoded is not routed through the resolution yet: Q93 of docs/work/open-questions.md.";

    private const int Mebibyte = 1024 * 1024;

    // The room the budget leaves: a delete's estimate and what it retires, less than a page of IDs.
    private const long Room = 6 * 1024;

    // The 1,024th delete fills the first page; the last entity is the one the delete of each test removes.
    private const long Big = 1;
    private const long Last = UnsavedChanges.PageIds + 1;

    [Fact(Skip = NotRoutedYet)]
    public async Task Single_delete_that_needs_a_page_of_deleted_IDs_while_a_held_read_keeps_retired_memory_waits_for_the_read_and_commits()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = await StoreAsync(master, bigData: 6 * Mebibyte);
        using var full = LeaveAbout(master, Room, out _);
        using var read = await DeleteAllButTheLastAsync(master);

        var waits = RefusedWriteWait.Begins(master);
        var delete = Task.Run(() => pieces.DeleteAsync(Last).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, delete);
        Assert.Equal(1, master.Counters.QueuedWrites);

        // The read leaves, with the state it found or the absence the delete left.
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });

        Assert.True((await delete.WaitAsync(Bound)).Changed);
        Assert.Null(pieces.Get(Last));
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    [Fact(Skip = NotRoutedYet)]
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

    [Fact(Skip = NotRoutedYet)]
    public async Task Write_batch_that_deletes_and_needs_a_page_of_deleted_IDs_the_budget_cannot_hold_after_its_resolution_is_WriteRejected_with_Limit_Memory_and_leaves_nothing_behind()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = await StoreAsync(master, bigData: null);
        var batch = master.CreateWriteBatch();
        batch.Delete("Piece", Last);
        using var full = LeaveAbout(master, Room, out _);
        using var read = await DeleteAllButTheLastAsync(master);
        var charged = master.InspectHeld().Charged;
        var position = master.Position;
        var journal = provider.Journal.Count;

        var waits = RefusedWriteWait.Begins(master);
        var commit = Task.Run(() => batch.CommitAsync().AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, commit);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });

        var refusal = await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        Assert.Equal(10, pieces.Get(Last)?.Name.Length);
        Assert.Equal(position, master.Position);
        Assert.Equal(journal, provider.Journal.Count);
        Assert.Equal(0, master.Counters.QueuedWrites);
        Assert.Equal(1, UnsavedPages(master));
        Assert.True(master.InspectHeld().Charged <= charged, "The refused write left a charge in the budget.");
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
