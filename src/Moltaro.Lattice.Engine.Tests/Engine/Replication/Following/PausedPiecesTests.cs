using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// When the caller awaits each large write, the stream pauses between two transactions of several frames; an idle
// child connection keeps every piece of its buffer, charged to the child, until the child needs memory: before it
// waits for memory it returns every piece no transaction holds, and the end of the connection releases them all
// (docs/design/milestone-1-engine-contract.md, "Assembly"). The tests force collections, so they run alone.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class PausedPiecesTests
{
    private const int Large = 1024 * 1024;

    // The memory limit of a child the test leaves no room on.
    private const long ChildLimit = 16L * Segment;

    private long _ids;

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task An_idle_child_connection_keeps_every_piece_of_a_large_transaction_charged_and_the_next_one_reuses_them()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;

        await InsertAsync(master, child, Large);
        var kept = buffer.Pieces.ToArray();
        var held = ExpectAtRest(child, allocator);

        Assert.True(kept.Length > TransactionAssembler.KeptPieces, $"After a transaction of 1 MiB the idle connection holds {kept.Length} pieces.");
        Assert.Equal(kept.Length, Pieces(held).Length);

        await InsertAsync(master, child, Large);
        await InsertAsync(master, child, 1_000);

        Assert.Equal(kept, buffer.Pieces);
        Assert.Equal(Pieces(held), Pieces(ExpectAtRest(child, allocator)));
    }

    // The child holds the application of a transaction of 1 MiB until a one-frame transaction waits on its connection;
    // before the second is applied the test leaves the child no room. When the child observes that it must wait for
    // memory, its buffer holds no piece: the second holds none, and every idle one was returned with its charge.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_child_that_waits_for_memory_first_returns_every_idle_piece_and_goes_on()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        var allocator = new CountingNativeAllocator();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = ulong.MaxValue;
        EngineDatabase? receiving = null;
        IDisposable? full = null;
        var piecesOfFirst = 0;
        int? piecesWhenWaiting = null;
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, ChildLimit),
            new EngineTestInputs
            {
                Allocator = allocator,
                DisableBackgroundMaintenance = true,
                AfterChildApplicationSuspended = () => suspended.TrySetResult(),
                BeforeChildTransactionFrame = (sequence, _) =>
                {
                    if (sequence == Volatile.Read(ref second) && full is null)
                    {
                        piecesOfFirst = receiving!.Follower!.Assembler.Large.Pieces.Count;
                        full = LeaveAbout(receiving, 0, out long _);
                    }
                },
                ObserveChildPressure = _ => piecesWhenWaiting ??= receiving!.Follower!.Assembler.Large.Pieces.Count,
            });
        receiving = child;
        var buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;
        var pieces = master.Set<PieceSchema.Piece>();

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

        await Eventually.HoldsAsync(() => piecesWhenWaiting is not null, "The child never waited for memory.");
        full!.Dispose();
        await child.WaitForPositionAsync(small.Position, Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.True(piecesOfFirst > TransactionAssembler.KeptPieces, $"The first transaction took {piecesOfFirst} pieces.");
        Assert.Equal(0, piecesWhenWaiting);
        Assert.Empty(buffer.Pieces);
        Assert.Empty(Pieces(ExpectAtRest(child, allocator)));
    }

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task The_end_of_the_connection_releases_every_piece_kept_through_a_pause()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address,
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        var following = child.FollowingTask!;
        await InsertAsync(master, child, Large);
        var watched = Watch(child.Follower!.Assembler.Large.Pieces);

        relay.Cut();
        await following.WaitAsync(Bound);

        Assert.True(watched.Count > 2 * TransactionAssembler.KeptPieces, $"At the end the connection held {watched.Count / 2} pieces.");
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "TransferBuffer");
        Assert.Equal(0, Collect(watched));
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

    private static HeldArray[] Pieces(HeldMemory held) =>
        [.. held.Arrays.Where(array => array.Owner == "TransferBuffer" && array.ElementType == typeof(byte))];

    // A weak reference to every piece and to its bytes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> Watch(IReadOnlyList<TransferPiece> pieces) =>
        [.. pieces.SelectMany(piece => new WeakReference[] { new(piece), new(piece.Bytes) })];

    // The watched objects still reachable once full collections have run until none is, or until the bound: a thread
    // that is still leaving the ended connection may hold them for a moment.
    private static int Collect(List<WeakReference> watched)
    {
        var deadline = DateTime.UtcNow + Bound;

        do
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        while (watched.Any(reference => reference.IsAlive) && DateTime.UtcNow < deadline);

        return watched.Count(reference => reference.IsAlive);
    }
}
