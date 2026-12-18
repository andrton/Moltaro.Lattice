using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.PatternedInserts;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A child's connection keeps the pieces of a transaction of several frames, whether the next transactions arrive back
// to back or after a pause of the stream: an idle connection holds the pieces of the largest transaction it applied,
// charged to the child, and the next ones reuse them (docs/design/milestone-1-engine-contract.md, "Assembly"). A
// transaction of one frame takes no piece. The tests count the allocation of the whole process, so they run alone.
[Collection<WholeProcessAllocationCollection>]
public sealed class TransactionBufferTests
{
    private const int Piece = TransferBuffer.PieceSize;

    private const int Large = 1024 * 1024;

    // The pieces of a transaction of 256 KiB, which the transactions of these tests stay below or go beyond.
    private const int FourPieces = 4;

    // The one-frame transactions of a measured window.
    private const int Small = 64;

    private readonly PatternedInserts _inserts = new();

    [Fact]
    public async Task From_a_new_connection_a_transaction_of_1_MiB_keeps_all_its_pieces_charged_through_the_pause_and_the_next_one_reuses_them()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        await _inserts.InsertAsync(master, child, Large);
        var kept = ExpectKept(child, allocator, [], PiecesOf(Large));
        var held = ExpectAtRest(child, allocator);

        // The list of the pieces has room for them and, as it grows by doubling, for no more than twice as many.
        Assert.All(Arrays(held, typeof(TransferPiece)), list => Assert.InRange(list.Length, kept.Length, 2 * kept.Length));

        await _inserts.InsertAsync(master, child, Large + 1);
        ExpectKept(child, allocator, kept, PiecesOf(Large + 1));
        Assert.Equal(Buffer(held), Buffer(ExpectAtRest(child, allocator)));
    }

    [Fact]
    public async Task A_connection_keeps_the_pieces_of_the_largest_transaction_it_applied_through_one_frame_ones_and_larger_ones_reuse_them()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        var threeAndAHalf = (FourPieces * Piece) - (Piece / 2);
        await _inserts.InsertAsync(master, child, threeAndAHalf);
        var kept = ExpectKept(child, allocator, [], PiecesOf(threeAndAHalf));
        var ordinary = await OneFrameAllocationAsync(master, child);

        var fourAndAHalf = (FourPieces * Piece) + (Piece / 2);
        await _inserts.InsertAsync(master, child, fourAndAHalf);
        kept = ExpectKept(child, allocator, kept, PiecesOf(fourAndAHalf));

        await _inserts.InsertAsync(master, child, Large);
        kept = ExpectKept(child, allocator, kept, PiecesOf(Large));

        var afterLarge = await OneFrameAllocationAsync(master, child);
        ExpectKept(child, allocator, kept, kept.Length);
        Assert.True(afterLarge <= ordinary + 1024,
            $"After a transaction of 1 MiB a one-frame transaction allocates {afterLarge:F0} bytes in the process, before it {ordinary:F0}.");

        await _inserts.InsertAsync(master, child, Large + 1);
        ExpectKept(child, allocator, kept, PiecesOf(Large + 1));
    }

    // The child holds the application of the first of two transactions of 1 MiB until bytes of the second wait on its
    // connection, so that the second arrives while the first is applied.
    [Fact]
    public async Task Transactions_of_several_frames_that_arrive_back_to_back_reuse_the_pieces_and_the_connection_keeps_them_all_once_the_stream_pauses()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = ulong.MaxValue;
        var piecesOfSecond = new List<TransferPiece[]>();
        TransferBuffer? buffer = null;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            AfterChildApplicationSuspended = () => suspended.TrySetResult(),
            BeforeChildTransactionFrame = (sequence, _) =>
            {
                if (sequence == Volatile.Read(ref second))
                {
                    piecesOfSecond.Add([.. buffer!.Pieces]);
                }
            },
        });
        buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;
        Volatile.Write(ref second, master.Position.Sequence + 2);

        TransferPiece[] piecesOfFirst;
        Task inserting;
        using (child.SuspendApplying())
        {
            inserting = Task.WhenAll(_inserts.InsertAsync(master, child, Large), _inserts.InsertAsync(master, child, Large));
            await suspended.Task.WaitAsync(Bound);
            piecesOfFirst = [.. buffer.Pieces];
            await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                "No byte of the second transaction arrived while the first waited to be applied.");
        }

        await inserting;

        Assert.True(piecesOfFirst.Length > FourPieces, $"The first transaction took {piecesOfFirst.Length} pieces.");
        Assert.NotEmpty(piecesOfSecond);
        Assert.All(piecesOfSecond, pieces => Assert.Equal(piecesOfFirst, pieces));
        ExpectKept(child, allocator, piecesOfFirst, piecesOfFirst.Length);
    }

    [Fact]
    public async Task A_transaction_of_one_frame_takes_no_piece_on_a_child_connection_that_has_none()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        await _inserts.InsertAsync(master, child, 1_000);

        Assert.Empty(child.Follower!.Assembler.Large.Pieces);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "TransferBuffer");
    }

    // The allocation of the whole process for each of Small inserts of one-frame transactions, each applied and
    // acknowledged by the child before the next, less the arrays the shared pools allocate to keep meanwhile
    // (SharedPoolArrays): a write on a thread of the pool whose slot is empty, new or trimmed, has the pool allocate
    // the array it then keeps there, 65,536 bytes for the hash of the request. A window in which the pools let go of
    // arrays, as a full collection under a high memory load makes them do, measures their restocking: it is measured
    // again.
    private async Task<double> OneFrameAllocationAsync(EngineDatabase master, EngineDatabase child)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            using var pools = new SharedPoolArrays();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var insert = 0; insert < Small; insert++)
            {
                await _inserts.InsertAsync(master, child, 1_000);
            }

            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            if (pools.Trimmed == 0 && pools.UnsizedTrims == 0)
            {
                return (allocated - pools.Restocked) / (double)Small;
            }

            Assert.True(waited.Elapsed < Bound, "The shared pools let go of arrays in every window measured within the bound.");
        }
    }

    // The connection holds the pieces kept first, the same arrays, and the count given in all; the charge of the child
    // is its inventory, every piece the connection holds included. Returns the pieces it holds.
    private static TransferPiece[] ExpectKept(EngineDatabase child, CountingNativeAllocator allocator, TransferPiece[] kept, int count)
    {
        var pieces = child.Follower!.Assembler.Large.Pieces.ToArray();

        Assert.Equal(count, pieces.Length);
        Assert.Equal(kept, pieces[..kept.Length]);
        Assert.Equal(count, Arrays(ExpectAtRest(child, allocator), typeof(byte)).Length);

        return pieces;
    }

    private static HeldArray[] Buffer(HeldMemory held) => [.. held.Arrays.Where(array => array.Owner == "TransferBuffer")];

    private static HeldArray[] Arrays(HeldMemory held, Type element) => [.. Buffer(held).Where(array => array.ElementType == element)];
}
