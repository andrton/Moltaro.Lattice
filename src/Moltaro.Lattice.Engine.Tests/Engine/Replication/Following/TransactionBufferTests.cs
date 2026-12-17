using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A child's connection keeps the pieces of a transaction of several frames while more of the stream has arrived, so
// that transactions arriving back to back reuse them; once a transaction is applied and nothing more has arrived, it
// keeps the room of an ordinary one (TransactionAssembler.KeptPieces) and lets go of the pieces beyond, with their
// charge, so that it does not keep the room of the largest transaction it applied (docs/design/milestone-1-engine-
// contract.md, "Assembly"). A transaction of one frame takes no piece and allocates nothing more.
// The transactions are inserts of Pieces on the master, whose Data sets how many pieces they take; the tests force
// collections and count the allocation of the whole process, so they run alone.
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

    [Fact]
    public async Task From_a_new_connection_a_transaction_of_1_MiB_leaves_the_pieces_of_an_ordinary_transaction_and_lets_go_of_the_rest()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;

        var returned = await InsertWatchingAsync(master, child, Large);

        await ExpectKeptPiecesAsync(buffer);
        var kept = buffer.Pieces.ToArray();
        var held = ExpectAtRest(child, allocator);
        Assert.Equal(TransactionAssembler.KeptPieces, Arrays(held, typeof(byte)).Length);
        Assert.All(Arrays(held, typeof(TransferPiece)), list => Assert.InRange(list.Length, 1, TransactionAssembler.KeptPieces));
        Assert.Equal(0, Collect(returned));

        await InsertAsync(master, child, Large + 1);
        await ExpectKeptAsync(child, allocator, kept, held);
    }

    [Fact]
    public async Task A_connection_that_holds_the_pieces_of_an_ordinary_transaction_keeps_them_through_larger_ones_and_one_frame_ones()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;

        await InsertAsync(master, child, (TransactionAssembler.KeptPieces * Piece) - (Piece / 2));
        await ExpectKeptPiecesAsync(buffer);
        var kept = buffer.Pieces.ToArray();
        var before = ExpectAtRest(child, allocator);
        var ordinary = await OneFrameAllocationAsync(master, child);

        await InsertAsync(master, child, (TransactionAssembler.KeptPieces * Piece) + (Piece / 2));
        await ExpectKeptAsync(child, allocator, kept, before);

        var returned = await InsertWatchingAsync(master, child, Large);
        await ExpectKeptAsync(child, allocator, kept, before);
        Assert.Equal(0, Collect(returned));

        var afterLarge = await OneFrameAllocationAsync(master, child);
        await ExpectKeptAsync(child, allocator, kept, before);
        Assert.True(afterLarge <= ordinary + 1024,
            $"After a transaction of 1 MiB a one-frame transaction allocates {afterLarge:F0} bytes in the process, before it {ordinary:F0}.");

        await InsertAsync(master, child, Large + 1);
        await ExpectKeptAsync(child, allocator, kept, before);
    }

    // The child holds the application of the first of two transactions of 1 MiB until bytes of the second wait on its
    // connection, so that the second arrives while the first is applied.
    [Fact]
    public async Task Transactions_of_several_frames_that_arrive_back_to_back_reuse_the_pieces_and_the_connection_keeps_those_of_an_ordinary_one_once_the_stream_pauses()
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
        await ExpectKeptPiecesAsync(buffer);
        Assert.Equal(TransactionAssembler.KeptPieces, Arrays(ExpectAtRest(child, allocator), typeof(byte)).Length);
    }

    // The child holds the application of a transaction of 1 MiB until a one-frame transaction waits on its connection,
    // so that it keeps the pieces of the first; before the second is applied the test leaves the child no room. The
    // child returns the pieces beyond those kept before it waits for memory, applies the second, and a write forwarded
    // through it is not refused for the memory those pieces held.
    [Fact]
    public async Task A_child_that_waits_for_memory_returns_the_idle_pieces_of_a_large_transaction_and_goes_on()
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
                await pieces.InsertAsync(Patterned(++_ids, Large)).AsTask().WaitAsync(Bound);
                small = await pieces.InsertAsync(Patterned(++_ids, 1_000)).AsTask().WaitAsync(Bound);
                Volatile.Write(ref second, small.Position.Sequence);
                await suspended.Task.WaitAsync(Bound);
                await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                    "No byte of the second transaction arrived while the first waited to be applied.");
            }

            await child.WaitForPositionAsync(small.Position, Bound);
            var forwarded = Patterned(++_ids, 1_000);
            var written = await child.Set<PieceSchema.Piece>().InsertAsync(forwarded).AsTask().WaitAsync(Bound);
            await child.WaitForPositionAsync(written.Position, Bound);

            Assert.NotNull(full);
            Assert.True(piecesOfFirst.Length > TransactionAssembler.KeptPieces, $"The first transaction took {piecesOfFirst.Length} pieces.");
            Assert.Equal(piecesOfFirst[..TransactionAssembler.KeptPieces], buffer.Pieces);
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
    // acknowledged it, which, with nothing more of the stream arrived, it does after it has let go of the pieces of the
    // transaction, and checks every byte of it on the child.
    private async Task InsertAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        var piece = Patterned(++_ids, data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.True(piece.Data.AsSpan().SequenceEqual(child.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs on the child.");
    }

    // The same, holding the child's publication while the buffer holds every piece of the transaction, to watch the
    // pieces beyond those kept.
    private async Task<List<WeakReference>> InsertWatchingAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        List<WeakReference> watched;
        using (var held = HeldPublication.Arm(child, PublicationPointEnum.BeforePosition))
        {
            var inserting = InsertAsync(master, child, data);
            await held.ReachedAsync();
            watched = WatchBeyond(child);
            held.Release();
            await inserting;
        }

        return watched;
    }

    // A weak reference to every piece beyond those kept and to its bytes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> WatchBeyond(EngineDatabase child)
    {
        var pieces = child.Follower!.Assembler.Large.Pieces;
        Assert.True(pieces.Count > TransactionAssembler.KeptPieces, $"The transaction took {pieces.Count} pieces, no more than those kept.");

        return [.. pieces.Skip(TransactionAssembler.KeptPieces).SelectMany(piece => new WeakReference[] { new(piece), new(piece.Bytes) })];
    }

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

    // The connection holds the pieces it kept, the same arrays, and nothing more, and the charge of the child is its
    // inventory: the pieces it let go of took their charge with them.
    private static async Task ExpectKeptAsync(EngineDatabase child, CountingNativeAllocator allocator, TransferPiece[] kept, HeldMemory before)
    {
        var buffer = child.Follower!.Assembler.Large;
        await ExpectKeptPiecesAsync(buffer);
        Assert.Equal(kept, buffer.Pieces);
        var held = ExpectAtRest(child, allocator);
        Assert.Equal(Buffer(before), Buffer(held));
    }

    // A heartbeat may arrive beside the acknowledgement; the connection then lets go of the pieces at its next wait.
    private static Task ExpectKeptPiecesAsync(TransferBuffer buffer) =>
        Eventually.HoldsAsync(() => buffer.Pieces.Count == TransactionAssembler.KeptPieces,
            $"The connection does not hold the {TransactionAssembler.KeptPieces} pieces it keeps.");

    private static HeldArray[] Buffer(HeldMemory held) => [.. held.Arrays.Where(array => array.Owner == "TransferBuffer")];

    private static HeldArray[] Arrays(HeldMemory held, Type element) => [.. Buffer(held).Where(array => array.ElementType == element)];

    // The objects still alive after a full collection.
    private static int Collect(List<WeakReference> watched)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        return watched.Count(reference => reference.IsAlive);
    }

    private static PieceSchema.Piece Patterned(long id, int data)
    {
        var piece = PieceSchema.Of(id, 8, data: data);
        for (var index = 0; index < data; index++)
        {
            piece.Data![index] = (byte)((index * 31) + id);
        }

        return piece;
    }
}
