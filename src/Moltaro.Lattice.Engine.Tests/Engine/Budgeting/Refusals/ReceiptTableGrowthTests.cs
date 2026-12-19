using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A write that needs room in the table of the results of operations of a MemoryOnly master is refused for
// memory only as any write is: when it does not fit beside the stored data, never for memory that is retired
// and not freed yet or that another write holds for a time (docs/decisions/write-admission.md, the amendment
// of 16 November 2026; docs/design/write-path.md, "The refusal"). The table holds its results in pages of 128,
// charged to the budget, and keeps the last place of a page for a single delete, so the 128th write of a
// database that is not a delete needs the second page. Each test makes 127 writes, most of them deletes of an
// absent key, and then holds a charged array that leaves no room in the budget (LeaveAbout), so that the 128th
// write finds no room for the page:
// - While a read held inside the protection (HeldRead) keeps a deleted entity of 6 MiB, the write waits for
//   the read, which the switch of a refused write tells (RefusedWriteWait), and completes once the read has
//   left and what it kept is freed. The arena keeps no empty segment (ArenaOptions.ReservedSegments), so the
//   segment the entity filled goes back to the budget when it is freed.
// - While an update that assigns 1 MiB is held in the persistence step of the test (HeldPersistence) with its
//   estimate in the budget, the write waits for it and completes once it is published.
// - When nothing it waits for frees room for the page, the write is WriteRejected with Limit Memory after the
//   read it waited for has left, and leaves nothing behind: no entity, no position, no write admitted, no
//   page and no charge; the place kept for a single delete is still there.
// - A repeat of the write, under its operation ID, made while the write waits, joins it: the write is
//   executed once, and both calls get its result.
// Every wait is bounded.
public sealed class ReceiptTableGrowthTests
{
    private const int Mebibyte = 1024 * 1024;

    // The writes the first page holds before a write that is not a delete needs the second (see the class).
    private const int FirstPage = 127;

    // The key of the deletes that fill the first page; no write of the tests stores it.
    private const long Absent = 99;

    [Fact]
    public async Task Write_that_needs_a_page_of_results_while_a_held_read_keeps_retired_memory_waits_for_the_read_and_completes()
    {
        await using var database = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = 4L * Segment + Mebibyte, ReservedSegments = 0 },
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
        });
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await pieces.InsertAsync(PieceSchema.Of(2, name: 10, data: 6 * Mebibyte));
        await FillTheFirstPageAsync(database, made: 2);

        // The held read keeps the entity the 127th write deletes.
        using var read = await HeldRead.StartAsync(database, () => pieces.Get(2L)?.Name.Length);
        Assert.True((await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(1, ReceiptPages(database));
        using var full = LeaveAbout(database, 0, out _);

        var waits = RefusedWriteWait.Begins(database);
        var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask());

        await ExpectWaitingAsync(waits, write);
        Assert.Equal(1, database.Counters.QueuedWrites);

        // The read leaves, with the state it found or the absence the delete left.
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });

        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(10, pieces.Get(3L)?.Name.Length);
        Assert.Null(pieces.Get(2L));
        Assert.Equal(2, ReceiptPages(database));
        Assert.Equal(0, database.Counters.QueuedWrites);
    }

    [Fact]
    public async Task Write_that_needs_a_page_of_results_while_an_earlier_write_holds_its_estimate_waits_for_that_write_and_completes()
    {
        var storage = new HeldPersistence(holding: false);
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), storage: storage);
        var pieces = database.Set<PieceSchema.Piece>();

        try
        {
            await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
            await FillTheFirstPageAsync(database, made: 1);
            storage.Hold();

            // The 127th write: an update whose estimate holds the bytes of its command until it completes.
            var update = database.Set("Piece").CreateUpdate(1L);
            update.Assign("Data", new byte[Mebibyte]);
            var updating = update.CommitAsync().AsTask();
            var heldUpdate = await storage.NextAsync();
            Assert.Equal(1, ReceiptPages(database));
            using var full = LeaveAbout(database, 0, out _);

            var waits = RefusedWriteWait.Begins(database);
            var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(2, name: 10)).AsTask());

            await ExpectWaitingAsync(waits, write);
            Assert.Equal(2, database.Counters.QueuedWrites);

            storage.ReleaseAll();
            heldUpdate.Release();

            Assert.True((await updating.WaitAsync(Bound)).Changed);
            Assert.True((await write.WaitAsync(Bound)).Changed);
            Assert.Equal(Mebibyte, pieces.Get(1L)?.Data?.Length);
            Assert.Equal(10, pieces.Get(2L)?.Name.Length);
            Assert.Equal(2, ReceiptPages(database));
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Write_that_needs_a_page_of_results_the_budget_cannot_hold_after_its_resolution_is_WriteRejected_with_Limit_Memory_and_leaves_nothing_behind()
    {
        await using var database = await OperationMaster.OpenAsync(new ControlledTime());
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await pieces.InsertAsync(PieceSchema.Of(2, name: 10));
        await FillTheFirstPageAsync(database, made: 2);

        // The held read keeps the entity the 127th write deletes, which frees no room for a page.
        using var read = await HeldRead.StartAsync(database, () => pieces.Get(2L)?.Name.Length);
        Assert.True((await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(1, ReceiptPages(database));
        using var full = LeaveAbout(database, 0, out _);
        var charged = database.InspectHeld().Charged;
        var position = database.Position;

        var waits = RefusedWriteWait.Begins(database);
        var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask());

        await ExpectWaitingAsync(waits, write);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { 10, null });

        var refusal = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        Assert.Null(pieces.Get(3L));
        Assert.Equal(position, database.Position);
        Assert.Equal(0, database.Counters.QueuedWrites);
        Assert.Equal(1, ReceiptPages(database));
        Assert.True(database.InspectHeld().Charged <= charged, "The refused write left a charge in the budget.");

        // The last place of the first page is still kept for a single delete.
        Assert.True((await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(1, ReceiptPages(database));
    }

    [Fact]
    public async Task Repeat_of_a_write_that_waits_for_a_page_of_results_joins_it_and_the_write_is_executed_once()
    {
        var storage = new HeldPersistence(holding: false);
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add, storage);
        var pieces = database.Set<PieceSchema.Piece>();

        try
        {
            await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
            await FillTheFirstPageAsync(database, made: 1);
            storage.Hold();

            var update = database.Set("Piece").CreateUpdate(1L);
            update.Assign("Data", new byte[Mebibyte]);
            var updating = update.CommitAsync().AsTask();
            var heldUpdate = await storage.NextAsync();
            using var full = LeaveAbout(database, 0, out _);

            var waits = RefusedWriteWait.Begins(database);
            var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(2, name: 10)).AsTask());

            await ExpectWaitingAsync(waits, write);
            var id = captured[^1];
            var repeat = pieces.InsertAsync(PieceSchema.Of(2, name: 10), id).AsTask();

            Assert.False(repeat.IsCompleted, $"The repeat ended while the write it repeats waited: {Outcome(repeat)}.");
            Assert.Equal(LatticeOperationStateEnum.Pending, (await database.GetOperationStatusAsync(id)).State);

            storage.ReleaseAll();
            heldUpdate.Release();

            var updated = await updating.WaitAsync(Bound);
            var written = await write.WaitAsync(Bound);

            Assert.Equal(written, await repeat.WaitAsync(Bound));
            Assert.Equal(id, written.OperationId);
            Assert.Equal(updated.Position.Sequence + 1, written.Position.Sequence);
            Assert.Equal(written.Position, database.Position);
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // Deletes of an absent key after the writes made so far, until the first page holds the results of 126 writes:
    // the next write of each test is the 127th, and the one after it needs the second page.
    private static async Task FillTheFirstPageAsync(EngineDatabase database, int made)
    {
        var pieces = database.Set<PieceSchema.Piece>();

        for (var results = made; results < FirstPage - 1; results++)
        {
            Assert.False((await pieces.DeleteAsync(Absent).AsTask().WaitAsync(Bound)).Changed);
        }

        Assert.Equal(1, ReceiptPages(database));
    }

    // The pages of the table of the results of operations the instance holds.
    private static int ReceiptPages(EngineDatabase database) =>
        database.InspectHeld().Arrays.Count(array => array.Owner == nameof(OperationReceipts) && array.ElementType == typeof(OperationReceipt));

    // The write began to wait before it ended; a write refused at once ends without waiting.
    private static async Task ExpectWaitingAsync(Task waits, Task<LatticeWriteResult> write)
    {
        await Task.WhenAny(waits, write).WaitAsync(Bound);

        Assert.True(waits.IsCompleted, $"The write ended without waiting for the memory it needs: {Outcome(write)}.");
        Assert.False(write.IsCompleted, $"The write ended while what holds the memory it needs was in progress: {Outcome(write)}.");
    }

    private static string Outcome(Task task) => task.IsCompleted ? task.Exception?.InnerException?.ToString() ?? "it completed" : "it had not ended";
}
