using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// The pages of the table of the results of operations of a MemoryOnly master. A page holds 128 results and keeps
// its last place for a single delete, so the 128th write of a database that is not a delete needs the second page.
internal static class ReceiptPages
{
    // The writes the first page holds before a write that is not a delete needs the second.
    public const int FirstPage = 127;

    // The key of the deletes that fill the first page; no write of the tests stores it.
    public const long Absent = 99;

    // The pages the instance holds.
    public static int Count(EngineDatabase database) =>
        database.InspectHeld().Arrays.Count(array => array.Owner == nameof(OperationReceipts) && array.ElementType == typeof(OperationReceipt));

    // Deletes of an absent key after the writes made so far, until the first page holds the results of 126 writes:
    // the next write is the 127th, and the one after it needs the second page.
    public static async Task FillTheFirstAsync(EngineDatabase database, int made)
    {
        var pieces = database.Set<PieceSchema.Piece>();

        for (var results = made; results < FirstPage - 1; results++)
        {
            Assert.False((await pieces.DeleteAsync(Absent).AsTask().WaitAsync(Bound)).Changed);
        }

        Assert.Equal(1, Count(database));
    }

    // The update of entity 1, the 127th write, that the persistence step holds with an estimate of 1 MiB in the
    // budget, and the charged array that leaves no room in the budget.
    public static async Task<(Task<LatticeWriteResult> Updating, HeldCommit Held, IDisposable Full)> HoldAnUpdateInFlightAsync(
        EngineDatabase database, HeldPersistence storage)
    {
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await FillTheFirstAsync(database, made: 1);
        storage.Hold();

        var update = database.Set("Piece").CreateUpdate(1L);
        update.Assign("Data", new byte[1024 * 1024]);
        var updating = update.CommitAsync().AsTask();
        var held = await storage.NextAsync();
        Assert.Equal(1, Count(database));

        return (updating, held, LeaveAbout(database, 0, out _));
    }

    // A read held inside the protection that keeps entity 2, deleted by the 127th write, which frees no room for a
    // page; and the charged array that leaves no room in the budget. Entity 1 stays stored. The read tolerates the
    // close.
    public static async Task<(HeldRead Read, IDisposable Full)> HoldARefusingReadAsync(EngineDatabase database)
    {
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await pieces.InsertAsync(PieceSchema.Of(2, name: 10));
        await FillTheFirstAsync(database, made: 2);

        var read = await HeldRead.StartAsync(database, () =>
        {
            try
            {
                return pieces.Get(2L)?.Name.Length;
            }
            catch (ObjectDisposedException)
            {
                return -1;
            }
        });

        try
        {
            Assert.True((await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
            Assert.Equal(1, Count(database));
            return (read, LeaveAbout(database, 0, out _));
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }
}
