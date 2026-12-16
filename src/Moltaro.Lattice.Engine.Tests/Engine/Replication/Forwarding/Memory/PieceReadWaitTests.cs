using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The one wait of the master for the reads that hold retired memory while pieces of requests wait in the line of
// memory (WriteCoordinator.FreeRetired), asked for here as a waiting piece asks for it. Each read is held inside the
// protection (HeldRead) while the primary index of Piece grows, so that it holds the tables that growth retires; with
// background maintenance off, only that wait frees them.
public sealed class PieceReadWaitTests
{
    private long _next = 1;

    // Three pieces ask while three reads hold what three growths retired. The wait serves the oldest epoch first:
    // once the first two reads have left, what they held is freed, though the third still holds what was retired
    // last and a piece asked for it.
    [Fact]
    public async Task What_a_read_that_leaves_first_held_is_freed_while_a_later_read_holds_what_a_later_piece_asked_for()
    {
        await using var master = await OpenAsync();
        var coordinator = master.Parts!.Coordinator;
        using var pieces = new CancellationTokenSource();

        using var first = await HoldAGrowthAsync(master);
        coordinator.FreeRetired(pieces.Token);
        var underTheFirst = master.Counters.RetiredIndexBytes;
        using var second = await HoldAGrowthAsync(master);
        coordinator.FreeRetired(pieces.Token);
        var underTheFirstTwo = master.Counters.RetiredIndexBytes;
        using var third = await HoldAGrowthAsync(master);
        coordinator.FreeRetired(pieces.Token);
        var underAllThree = master.Counters.RetiredIndexBytes;

        // The first read leaves, and what it held is freed before the second leaves.
        await first.ReleaseAsync();
        await Eventually.HoldsAsync(() => master.Counters.RetiredIndexBytes == underAllThree - underTheFirst,
            "What the first read held was not freed once it had left.");

        await second.ReleaseAsync();
        await Eventually.HoldsAsync(() => master.Counters.RetiredIndexBytes == underAllThree - underTheFirstTwo,
            "What the second read held was not freed once it had left.");
        Assert.False(third.HasLeft);

        await third.ReleaseAsync();
        await Eventually.HoldsAsync(() => master.Counters.RetiredIndexBytes == 0, "What the third read held was not freed once it had left.");
        await pieces.CancelAsync();
    }

    // Two pieces ask while one read holds retired memory, and the connection of one of them ends: the wait goes on
    // for the other, and frees what the read held once it has left.
    [Fact]
    public async Task A_piece_that_stops_waiting_leaves_the_wait_for_the_reads_to_a_piece_that_still_waits()
    {
        await using var master = await OpenAsync();
        var coordinator = master.Parts!.Coordinator;
        using var ended = new CancellationTokenSource();
        using var waiting = new CancellationTokenSource();

        using var read = await HoldAGrowthAsync(master);
        coordinator.FreeRetired(ended.Token);
        coordinator.FreeRetired(waiting.Token);
        await ended.CancelAsync();

        await read.ReleaseAsync();

        await Eventually.HoldsAsync(() => master.Counters.RetiredIndexBytes == 0, "What the read held was not freed once it had left.");
        await waiting.CancelAsync();
    }

    // A master with piece 1 stored and nothing retired.
    private async Task<EngineDatabase> OpenAsync()
    {
        var master = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs { DisableBackgroundMaintenance = true });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(_next++, 8));
        master.DrainRetired();
        Assert.Equal(0, master.Counters.RetiredIndexBytes);
        return master;
    }

    // Holds a read of piece 1 inside the protection and inserts pieces until the primary index of Piece grows.
    private async Task<HeldRead> HoldAGrowthAsync(EngineDatabase master)
    {
        var read = await HeldRead.StartAsync(master, () => master.Set<PieceSchema.Piece>().Get(1L)?.Id);
        var retired = master.Counters.RetiredIndexBytes;

        try
        {
            while (master.Counters.RetiredIndexBytes == retired)
            {
                Assert.True(_next < 100_000, "The primary index of Piece did not grow.");

                using var batch = master.CreateWriteBatch();
                for (var count = 0; count < 64; count++)
                {
                    batch.Insert(PieceSchema.Of(_next++, 8));
                }

                await batch.CommitAsync().AsTask().WaitAsync(Bound);
            }

            return read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }
}
