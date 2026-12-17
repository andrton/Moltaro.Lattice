using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Transactions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// Probes of the breaker, target 3. The connection of a child ends with a reset while the child has put together the
// first frames of a transaction of 1 or 4 MiB, from a new connection and from one that kept the pieces of a large
// transaction (TransactionAssembler.KeptPieces); the link stops the stream there before the cut (StoppingLink.Cut).
// Nothing of the transaction is applied, the child returns to rest with no piece of a transfer charged or reachable,
// and a child that loads the master afterwards receives the transaction and the next large one whole, byte for byte.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LostTransactionProbes
{
    private const int Mebibyte = 1024 * 1024;

    // The frames of the transaction the child has received when its connection is cut.
    private const int CutAt = 3;

    private readonly List<WeakReference> _pieces = [];

    private long _ids;

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task A_transaction_lost_midway_leaves_its_child_at_rest_with_no_piece_and_a_reloaded_child_receives_the_next_whole(
        int mebibytes, bool keptPieces)
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;
        if (keptPieces)
        {
            await InsertAsync(master, child, 2 * Mebibyte);
            // A heartbeat may arrive beside the acknowledgement; the connection then lets go of the pieces at its next wait.
            await Eventually.HoldsAsync(() => child.Follower!.Assembler.Large.Pieces.Count == TransactionAssembler.KeptPieces,
                "The connection does not hold the pieces it keeps.");
        }

        var applied = child.Position;
        var lostSequence = master.Position.Sequence + 1;
        link.Arm(lostSequence, CutAt, bytes: 0);
        var lost = Patterned(++_ids, mebibytes * Mebibyte);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(lost).AsTask().WaitAsync(Bound);
        Assert.Equal(lostSequence, written.Position.Sequence);
        await link.StoppedAsync();
        await Eventually.HoldsAsync(() => buffer.Length == link.EffectsBeforeStop,
            $"The child did not put together the {CutAt} frames of the transaction before the stop.");
        Watch(buffer.Pieces);
        link.Cut();
        await child.FollowingTask!.WaitAsync(Bound);

        Assert.Equal(applied, child.Position);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(lost.Id));
        Assert.NotEmpty(_pieces);
        var held = ExpectAtRest(child, allocator);
        Assert.DoesNotContain(held.Arrays, array => array.Owner == "TransferBuffer");
        Assert.Equal(0, Collect(_pieces));

        await using var reloaded = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
        ExpectSame(lost, reloaded);
        await InsertAsync(master, reloaded, (mebibytes * Mebibyte) + 1);
        Assert.Equal(TransactionAssembler.KeptPieces, reloaded.Follower!.Assembler.Large.Pieces.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Watch(IReadOnlyList<Moltaro.Lattice.Replication.Load.TransferPiece> pieces)
    {
        foreach (var piece in pieces)
        {
            _pieces.Add(new WeakReference(piece));
            _pieces.Add(new WeakReference(piece.Bytes));
        }
    }

    private async Task InsertAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        var piece = Patterned(++_ids, data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        ExpectSame(piece, child);
    }

    private static void ExpectSame(PieceSchema.Piece piece, EngineDatabase node) =>
        Assert.True(piece.Data.AsSpan().SequenceEqual(node.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs.");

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
