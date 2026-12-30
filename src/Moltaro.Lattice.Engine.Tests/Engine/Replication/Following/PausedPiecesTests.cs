using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// When the caller awaits each large write, the stream pauses between two transactions of several frames; an idle
// child connection keeps every piece of its buffer, charged to the child, until the child needs memory: before it
// waits for memory, and before a write of the child is refused for memory, it returns every piece no transaction
// holds, and the end of the connection releases them all (docs/design/milestone-1-engine-contract.md, "Assembly").
// The tests force collections, so they run alone.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class PausedPiecesTests
{
    private const int Large = 1024 * 1024;

    // The pieces of a transaction of 256 KiB, which a transaction of 1 MiB goes beyond.
    private const int FourPieces = 4;

    // The memory limit of a child the test leaves no room on.
    private const long ChildLimit = 16L * Segment;

    // The requests of a child that reserve its memory.
    private const string SingleWrite = "a single write";

    private const string BatchWrite = "a batch";

    private const string LockRequest = "a lock request";

    private const string StatusLookup = "a status lookup";

    private readonly PatternedInserts _inserts = new();

    // The child holds the application of a transaction of 1 MiB until a one-frame transaction waits on its connection;
    // before the second is applied the test leaves the child no room. When the child observes that it must wait for
    // memory, its buffer holds no piece: the second holds none, and every idle one was returned with its charge. With
    // the room still taken, the child applies the second, and a write forwarded through it is not refused for the
    // memory those pieces held.
    [Fact]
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
            await pieces.InsertAsync(_inserts.Next(Large)).AsTask().WaitAsync(Bound);
            small = await pieces.InsertAsync(_inserts.Next(1_000)).AsTask().WaitAsync(Bound);
            Volatile.Write(ref second, small.Position.Sequence);
            await suspended.Task.WaitAsync(Bound);
            await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                "No byte of the second transaction arrived while the first waited to be applied.");
        }

        await Eventually.HoldsAsync(() => piecesWhenWaiting is not null, "The child never waited for memory.");
        LatticeWriteResult written;
        var forwarded = _inserts.Next(1_000);
        try
        {
            await child.WaitForPositionAsync(small.Position, Bound).AsTask().WaitAsync(Bound);
            written = await child.Set<PieceSchema.Piece>().InsertAsync(forwarded).AsTask().WaitAsync(Bound);
            await child.WaitForPositionAsync(written.Position, Bound).AsTask().WaitAsync(Bound);
        }
        finally
        {
            full!.Dispose();
        }

        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.True(piecesOfFirst > FourPieces, $"The first transaction took {piecesOfFirst} pieces.");
        Assert.Equal(0, piecesWhenWaiting);
        Assert.True(written.Changed);
        Assert.Equal(forwarded.Data, child.Set<PieceSchema.Piece>().Get(forwarded.Id)?.Data);
        Assert.Empty(buffer.Pieces);
        Assert.Empty(Pieces(ExpectAtRest(child, allocator)));
    }

    // After a transaction of 1 MiB the stream pauses, and the test leaves the child no room: only the idle pieces of its
    // buffer keep a request of the child from its memory. The request takes them back and succeeds, a single write, a
    // batch, a lock request and a status lookup alike.
    [Theory]
    [InlineData(SingleWrite)]
    [InlineData(BatchWrite)]
    [InlineData(LockRequest)]
    [InlineData(StatusLookup)]
    public async Task A_request_of_a_child_that_only_idle_pieces_keep_from_its_memory_takes_them_back_and_succeeds(string request)
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, ChildLimit),
            new EngineTestInputs { Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
        var buffer = child.Follower!.Assembler.Large;
        var earlier = await master.Set<PieceSchema.Piece>().InsertAsync(_inserts.Next(1_000)).AsTask().WaitAsync(Bound);
        await _inserts.InsertAsync(master, child, Large);
        var idle = buffer.Pieces.Count;

        using (LeaveAbout(child, 0, out _))
        {
            await SucceedsAsync(child, request, _inserts.Next(1_000), earlier.OperationId).WaitAsync(Bound);
        }

        Assert.True(idle > FourPieces, $"The transaction of 1 MiB left {idle} pieces.");
        Assert.Empty(buffer.Pieces);
    }

    [Fact]
    public async Task The_end_of_the_connection_releases_every_piece_kept_through_a_pause()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true, delivery: new StillTime());
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var delivery = new ControlledTime();
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address,
            new EngineTestInputs { Allocator = allocator, DeliveryTime = delivery, DisableBackgroundMaintenance = true });
        await _inserts.InsertAsync(master, child, Large);
        var watched = Watch(child.Follower!.Assembler.Large.Pieces);

        relay.Cut();
        await ReplicationNodes.PausesAsync(child, delivery);

        Assert.True(watched.Count > 2 * FourPieces, $"At the end the connection held {watched.Count / 2} pieces.");
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "TransferBuffer");
        Assert.Equal(0, Collect(watched));
    }

    // Makes the request of the child and checks what it succeeded with: a write or a batch of one insert commits the
    // piece, a lock request is granted, and a status lookup finds the earlier write committed.
    private static async Task SucceedsAsync(EngineDatabase child, string request, PieceSchema.Piece piece,
        LatticeOperationId earlier)
    {
        switch (request)
        {
            case LockRequest:
                await using (var handle = await child.Locks.AcquireExclusiveAsync("pieces"))
                {
                    Assert.NotNull(handle);
                }

                return;

            case StatusLookup:
                var status = await child.GetOperationStatusAsync(earlier);
                Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
                return;

            default:
                var written = await WriteAsync(child, piece, request == BatchWrite);
                Assert.True(written.Changed);
                Assert.Equal(piece.Data, child.Set<PieceSchema.Piece>().Get(piece.Id)?.Data);
                return;
        }
    }

    private static Task<LatticeWriteResult> WriteAsync(EngineDatabase child, PieceSchema.Piece piece, bool batch)
    {
        if (!batch)
        {
            return child.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask();
        }

        var writes = child.CreateWriteBatch();
        writes.Insert(piece);
        return writes.CommitAsync().AsTask();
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
