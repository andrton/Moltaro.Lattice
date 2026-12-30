using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.PatternedInserts;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// The connection of a child ends with a reset while the child has put together the first frames of a transaction of 1
// or 4 MiB, from a new connection and from one that kept every piece of a large transaction through a pause; the link
// stops the stream there before the cut (StoppingLink.Cut). Nothing of the transaction is applied, the child returns to
// rest with no piece of a transfer charged or reachable, and a child that loads the master afterwards receives the
// transaction and the next large one whole, byte for byte, and keeps its pieces.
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
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true, delivery: new StillTime());
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var delivery = new ControlledTime();
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address,
            new EngineTestInputs { Allocator = allocator, DeliveryTime = delivery, DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;
        if (keptPieces)
        {
            await InsertAsync(master, child, 2 * Mebibyte);
            Assert.Equal(PiecesOf(2 * Mebibyte), buffer.Pieces.Count);
        }

        var applied = child.Position;
        var lostSequence = master.Position.Sequence + 1;
        link.Arm(lostSequence, CutAt, bytes: 0);
        var lost = PieceSchema.Patterned(++_ids, mebibytes * Mebibyte);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(lost).AsTask().WaitAsync(Bound);
        Assert.Equal(lostSequence, written.Position.Sequence);
        await link.StoppedAsync();
        await Eventually.HoldsAsync(() => buffer.Length == link.EffectsBeforeStop,
            $"The child did not put together the {CutAt} frames of the transaction before the stop.");
        Watch(buffer.Pieces);
        link.Cut();
        await ReplicationNodes.PausesAsync(child, delivery);

        Assert.Equal(applied, child.Position);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(lost.Id));
        Assert.NotEmpty(_pieces);
        var held = ExpectAtRest(child, allocator);
        Assert.DoesNotContain(held.Arrays, array => array.Owner == "TransferBuffer");
        Assert.Equal(0, Collect(_pieces));

        await using var reloaded = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Time = new StillTime(), Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
        ExpectSame(lost, reloaded);
        await InsertAsync(master, reloaded, (mebibytes * Mebibyte) + 1);
        Assert.Equal(PiecesOf((mebibytes * Mebibyte) + 1), reloaded.Follower!.Assembler.Large.Pieces.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Watch(IReadOnlyList<TransferPiece> pieces)
    {
        foreach (var piece in pieces)
        {
            _pieces.Add(new WeakReference(piece));
            _pieces.Add(new WeakReference(piece.Bytes));
        }
    }

    private async Task InsertAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        var piece = PieceSchema.Patterned(++_ids, data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound).AsTask().WaitAsync(Bound);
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
}
