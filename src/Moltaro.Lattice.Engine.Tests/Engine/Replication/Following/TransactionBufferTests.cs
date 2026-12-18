using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A child's connection keeps the pieces of a transaction of several frames, so that the transactions after it reuse
// them, whether they arrive back to back or after a pause of the stream: an idle connection holds the pieces of the
// largest transaction it applied, charged to the child, and before the child waits for memory it returns every piece
// no transaction holds (docs/design/milestone-1-engine-contract.md, "Assembly"). A transaction of one frame takes no
// piece and allocates nothing more.
// The transactions are inserts of Pieces on the master, whose Data sets how many pieces they take; the tests count
// the allocation of the whole process, so they run alone.
[Collection<WholeProcessAllocationCollection>]
public sealed class TransactionBufferTests
{
    private const int Piece = TransferBuffer.PieceSize;

    private const int Large = 1024 * 1024;

    // The one-frame transactions of a measured window.
    private const int Small = 64;

    // The memory limit of a child the test leaves no room on.
    private const long ChildLimit = 16L * Segment;

    private long _ids;

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task From_a_new_connection_a_transaction_of_1_MiB_keeps_all_its_pieces_charged_through_the_pause_and_the_next_one_reuses_them()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        await InsertAsync(master, child, Large);
        var kept = ExpectKept(child, allocator, [], PiecesOf(Large));

        await InsertAsync(master, child, Large + 1);
        ExpectKept(child, allocator, kept, PiecesOf(Large + 1));
    }

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_connection_keeps_the_pieces_of_the_largest_transaction_it_applied_through_one_frame_ones_and_larger_ones_reuse_them()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        var threeAndAHalf = (TransactionAssembler.KeptPieces * Piece) - (Piece / 2);
        await InsertAsync(master, child, threeAndAHalf);
        var kept = ExpectKept(child, allocator, [], PiecesOf(threeAndAHalf));
        var ordinary = await OneFrameAllocationAsync(master, child);

        var fourAndAHalf = (TransactionAssembler.KeptPieces * Piece) + (Piece / 2);
        await InsertAsync(master, child, fourAndAHalf);
        kept = ExpectKept(child, allocator, kept, PiecesOf(fourAndAHalf));

        await InsertAsync(master, child, Large);
        kept = ExpectKept(child, allocator, kept, PiecesOf(Large));

        var afterLarge = await OneFrameAllocationAsync(master, child);
        ExpectKept(child, allocator, kept, kept.Length);
        Assert.True(afterLarge <= ordinary + 1024,
            $"After a transaction of 1 MiB a one-frame transaction allocates {afterLarge:F0} bytes in the process, before it {ordinary:F0}.");

        await InsertAsync(master, child, Large + 1);
        ExpectKept(child, allocator, kept, PiecesOf(Large + 1));
    }

    // The child holds the application of the first of two transactions of 1 MiB until bytes of the second wait on its
    // connection, so that the second arrives while the first is applied.
    [Fact(Skip = ReviewFixes.NotImplemented)]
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
            inserting = Task.WhenAll(InsertAsync(master, child, Large), InsertAsync(master, child, Large));
            await suspended.Task.WaitAsync(Bound);
            piecesOfFirst = [.. buffer.Pieces];
            await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                "No byte of the second transaction arrived while the first waited to be applied.");
        }

        await inserting;

        Assert.True(piecesOfFirst.Length > TransactionAssembler.KeptPieces, $"The first transaction took {piecesOfFirst.Length} pieces.");
        Assert.NotEmpty(piecesOfSecond);
        Assert.All(piecesOfSecond, pieces => Assert.Equal(piecesOfFirst, pieces));
        ExpectKept(child, allocator, piecesOfFirst, piecesOfFirst.Length);
    }

    // The child holds the application of a transaction of 1 MiB until a one-frame transaction waits on its connection,
    // so that it keeps the pieces of the first; before the second is applied the test leaves the child no room. The
    // child returns every idle piece before it waits for memory, applies the second, and a write forwarded through it
    // is not refused for the memory those pieces held.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_child_that_waits_for_memory_returns_every_idle_piece_of_a_large_transaction_and_goes_on()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = ulong.MaxValue;
        EngineDatabase? receiving = null;
        IDisposable? full = null;
        TransferPiece[] piecesOfFirst = [];
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, ChildLimit),
            new EngineTestInputs
            {
                DisableBackgroundMaintenance = true,
                AfterChildApplicationSuspended = () => suspended.TrySetResult(),
                BeforeChildTransactionFrame = (sequence, _) =>
                {
                    if (sequence == Volatile.Read(ref second) && full is null)
                    {
                        piecesOfFirst = [.. receiving!.Follower!.Assembler.Large.Pieces];
                        full = LeaveAbout(receiving, 0, out long _);
                    }
                },
            });
        receiving = child;
        var buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;
        var pieces = master.Set<PieceSchema.Piece>();

        try
        {
            LatticeWriteResult small;
            using (child.SuspendApplying())
            {
                await pieces.InsertAsync(PieceSchema.Patterned(++_ids, Large)).AsTask().WaitAsync(Bound);
                small = await pieces.InsertAsync(PieceSchema.Patterned(++_ids, 1_000)).AsTask().WaitAsync(Bound);
                Volatile.Write(ref second, small.Position.Sequence);
                await suspended.Task.WaitAsync(Bound);
                await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                    "No byte of the second transaction arrived while the first waited to be applied.");
            }

            await child.WaitForPositionAsync(small.Position, Bound);
            var forwarded = PieceSchema.Patterned(++_ids, 1_000);
            var written = await child.Set<PieceSchema.Piece>().InsertAsync(forwarded).AsTask().WaitAsync(Bound);
            await child.WaitForPositionAsync(written.Position, Bound);

            Assert.NotNull(full);
            Assert.True(piecesOfFirst.Length > TransactionAssembler.KeptPieces, $"The first transaction took {piecesOfFirst.Length} pieces.");
            Assert.Empty(buffer.Pieces);
            Assert.True(written.Changed);
            Assert.Equal(forwarded.Data, child.Set<PieceSchema.Piece>().Get(forwarded.Id)?.Data);
        }
        finally
        {
            full?.Dispose();
        }
    }

    [Fact]
    public async Task A_transaction_of_one_frame_takes_no_piece_on_a_child_connection_that_has_none()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        await InsertAsync(master, child, 1_000);

        Assert.Empty(child.Follower!.Assembler.Large.Pieces);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "TransferBuffer");
    }

    // Inserts a piece of patterned data of the length given on the master, waits until the child has applied it and
    // acknowledged it, and checks every byte of it on the child.
    private async Task InsertAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        var piece = PieceSchema.Patterned(++_ids, data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.True(piece.Data.AsSpan().SequenceEqual(child.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs on the child.");
    }

    // The pieces a transaction takes whose data has the length given, when that length ends no more than half a piece
    // past a whole number of pieces: the rest of the transaction is smaller than half a piece.
    private static int PiecesOf(int data) => (data / Piece) + 1;

    // The allocation of the whole process for each of Small inserts of one-frame transactions, each applied and
    // acknowledged by the child before the next, less the arrays the shared pools allocate to keep meanwhile
    // (SharedPoolArrays): a write on a thread of the pool whose slot is empty, new or trimmed, has the pool allocate
    // the array it then keeps there, 65,536 bytes for the hash of the request.
    private async Task<double> OneFrameAllocationAsync(EngineDatabase master, EngineDatabase child)
    {
        using var pools = new SharedPoolArrays();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        for (var insert = 0; insert < Small; insert++)
        {
            await InsertAsync(master, child, 1_000);
        }

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        return (allocated - pools.Restocked) / (double)Small;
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
