using Moltaro.Lattice.Engine.Writes;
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
}
