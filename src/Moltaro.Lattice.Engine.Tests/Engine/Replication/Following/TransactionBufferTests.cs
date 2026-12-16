using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A child's connection keeps the pieces of a transaction of several frames up to the room of an ordinary one
// (TransactionAssembler.KeptPieces) and returns the pieces beyond with their charge, so that it does not keep the room
// of the largest transaction it applied. A transaction of one frame takes no piece. The transactions are inserts of
// Pieces on the master, whose Data sets how many pieces they take.
public sealed class TransactionBufferTests
{
    private const int Piece = TransferBuffer.PieceSize;

    [Fact]
    public async Task After_a_transaction_of_1_MiB_the_child_connection_holds_the_pieces_of_an_ordinary_transaction_it_held_before_it()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var large = child.Follower!.Assembler.Large;

        // An ordinary transaction that fills the room the connection keeps.
        await InsertAsync(master, child, 1, (TransactionAssembler.KeptPieces * Piece) - (Piece / 2));
        Assert.Equal(TransactionAssembler.KeptPieces, large.Pieces.Count);
        var kept = large.Pieces.ToArray();
        var before = ExpectAtRest(child, allocator);

        // One piece beyond the room, then 1 MiB.
        await InsertAsync(master, child, 2, (TransactionAssembler.KeptPieces * Piece) + (Piece / 2));
        ExpectKept(child, allocator, kept, before);
        await InsertAsync(master, child, 3, 1024 * 1024);
        ExpectKept(child, allocator, kept, before);

        // A transaction of one frame takes no piece.
        await InsertAsync(master, child, 4, 1_000);
        ExpectKept(child, allocator, kept, before);

        // A second large transaction is whole.
        var data = await InsertAsync(master, child, 5, (1024 * 1024) + 1);
        Assert.Equal(data, child.Set<PieceSchema.Piece>().Get(5L)?.Data);
        ExpectKept(child, allocator, kept, before);
    }

    [Fact]
    public async Task A_transaction_of_one_frame_takes_no_piece_on_a_child_connection_that_has_none()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });

        await InsertAsync(master, child, 1, 1_000);

        Assert.Empty(child.Follower!.Assembler.Large.Pieces);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "TransferBuffer");
    }

    // Inserts a piece of the data length given on the master, waits until the child has applied it and returns its data.
    private static async Task<byte[]> InsertAsync(EngineDatabase master, EngineDatabase child, long id, int data)
    {
        var piece = PieceSchema.Of(id, 8, data: data);
        for (var index = 0; index < data; index++)
        {
            piece.Data![index] = (byte)((index * 31) + id);
        }

        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        return piece.Data!;
    }

    // The connection holds the pieces it kept, the same arrays, and nothing more, and the charge of the child is its
    // inventory: the pieces it returned took their charge with them.
    private static void ExpectKept(EngineDatabase child, CountingNativeAllocator allocator, TransferPiece[] kept, HeldMemory before)
    {
        Assert.Equal(kept, child.Follower!.Assembler.Large.Pieces);
        var held = ExpectAtRest(child, allocator);
        Assert.Equal(Buffer(before), Buffer(held));
    }

    private static HeldArray[] Buffer(HeldMemory held) => [.. held.Arrays.Where(array => array.Owner == "TransferBuffer")];
}
