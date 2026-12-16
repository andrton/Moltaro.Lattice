using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Transactions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// Probes of the breaker, target 3. The connection of a child ends with a reset while the child has put together the
// first frames of a transaction of 1 or 4 MiB, from a new connection and from one that kept the pieces of a large
// transaction (TransactionAssembler.KeptPieces). Nothing of the transaction is applied, the child returns to rest with
// no piece of a transfer charged or reachable, and a child that loads the master afterwards receives the transaction
// and the next large one whole, byte for byte.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LostTransactionProbes
{
    private const int Mebibyte = 1024 * 1024;

    // The frames of the transaction the child has received when its connection is cut.
    private const int CutAt = 3;

    private readonly List<WeakReference> _pieces = [];

    private EngineDatabase? _child;

    private HeldChildLink? _link;

    private ulong _lostSequence = ulong.MaxValue;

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
        await using var link = HeldChildLink.Start(master.ListenUri!);
        _link = link;
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true, BeforeChildTransactionFrame = CutMidway });
        _child = child;
        if (keptPieces)
        {
            await InsertAsync(master, child, 2 * Mebibyte);
            // A heartbeat may arrive beside the acknowledgement; the connection then lets go of the pieces at its next wait.
            await Eventually.HoldsAsync(() => child.Follower!.Assembler.Large.Pieces.Count == TransactionAssembler.KeptPieces,
                "The connection does not hold the pieces it keeps.");
        }

        var applied = child.Position;
        _lostSequence = master.Position.Sequence + 1;
        var lost = Patterned(++_ids, mebibytes * Mebibyte);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(lost).AsTask().WaitAsync(Bound);
        Assert.Equal(_lostSequence, written.Position.Sequence);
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

    // On the thread of the child that receives: at the frame CutAt of the transaction to lose, watches the pieces the
    // child holds and cuts the connection.
    private void CutMidway(ulong sequence, int received)
    {
        if (sequence != _lostSequence || received != CutAt)
        {
            return;
        }

        Watch(_child!.Follower!.Assembler.Large.Pieces);
        _link!.Cut();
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
