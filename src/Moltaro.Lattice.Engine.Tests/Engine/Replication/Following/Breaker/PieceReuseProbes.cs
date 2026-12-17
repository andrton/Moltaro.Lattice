using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// Probes of the breaker, target B. The buffer in which a child collects a transaction of several frames keeps its pieces
// while the stream goes on, so that transactions arriving back to back reuse them; once a transaction is applied and
// nothing more has arrived on the connection it keeps four pieces and returns the rest with their charge; the end of
// the connection releases them all (docs/design/milestone-1-engine-contract.md, "Assembly"). The child's clock of
// silence is controlled, so that a test sees the child wait to read (ControlledTime.ArmedTimers): it arms its wait for
// the next frame after it has decided what the buffer keeps. The tests force collections, so they run alone.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class PieceReuseProbes
{
    private const int Piece = TransferBuffer.PieceSize;

    private const int Mebibyte = 1024 * 1024;

    // The bytes of the first frame of the second transaction that reach the child with the end of the first.
    private const int FirstBytes = 40;

    // The frame of the second transaction at which the connection is cut.
    private const int CutAt = 3;

    private readonly List<WeakReference> _watched = [];

    private long _ids;

    // The first bytes of the second of two transactions of 1 MiB reach the child in the read that completes the first,
    // and nothing more of it arrives until the child has applied the first and waits to read: more of the stream has
    // arrived on the connection, so the second takes the pieces of the first.
    [Fact]
    public async Task A_transaction_whose_first_bytes_arrived_with_the_end_of_the_one_before_takes_its_pieces()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var silence = new ControlledTime();
        var second = ulong.MaxValue;
        TransferBuffer? buffer = null;
        TransferPiece[]? found = null;
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            SilenceTime = silence,
            BeforeChildTransactionFrame = (sequence, received) =>
            {
                if (sequence == Volatile.Read(ref second) && received == 0)
                {
                    found ??= [.. buffer!.Pieces];
                }
            },
        });
        buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;
        var first = master.Position.Sequence + 1;
        Volatile.Write(ref second, first + 1);
        link.Arm(first + 1, frame: 0, FirstBytes);

        var inserting = InsertTwoAsync(master, Mebibyte, Mebibyte);
        await link.StoppedAsync();
        await Eventually.HoldsAsync(() => child.Position.Sequence == first && silence.ArmedTimers == 1,
            "The child did not apply the first transaction and wait to read.");
        Assert.False(connection.HoldsUnreceived, "The first bytes of the second transaction were not received with the end of the first.");
        var kept = buffer.Pieces.Count;
        link.Release();
        var (_, ofSecond) = await inserting;
        await child.WaitForPositionAsync(ofSecond.Position, Bound);
        ExpectSame(ofSecond.Piece, child);

        Assert.True(found!.Length > TransactionAssembler.KeptPieces,
            $"With {FirstBytes} bytes of the next transaction received, the child kept {kept} pieces after a transaction of 1 MiB, and the next one found {found.Length}.");
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        Assert.Equal(TransactionAssembler.KeptPieces, buffer.Pieces.Count);
        ExpectAtRest(child, allocator);
    }

    // The stream of a transaction of 1 MiB stops after the frames given, and the child waits to read inside it: the
    // pieces that hold those frames stay as they are, and the transaction arrives whole once the stream goes on.
    [Theory]
    [InlineData(1)]
    [InlineData(CutAt)]
    [InlineData(16)]
    public async Task A_pause_inside_a_transaction_of_several_frames_leaves_its_pieces_and_it_arrives_whole(int frames)
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var silence = new ControlledTime();
        var target = ulong.MaxValue;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            SilenceTime = silence,
            BeforeChildTransactionFrame = (sequence, received) =>
            {
                if (sequence == Volatile.Read(ref target) && received == frames - 1)
                {
                    reached.TrySetResult();
                }
            },
        });
        var buffer = child.Follower!.Assembler.Large;
        var earlier = await InsertAsync(master, Mebibyte);
        await child.WaitForPositionAsync(earlier.Position, Bound);
        Volatile.Write(ref target, master.Position.Sequence + 1);
        link.Arm(master.Position.Sequence + 1, frames, bytes: 0);

        var inserting = InsertAsync(master, Mebibyte);
        await link.StoppedAsync();
        await reached.Task.WaitAsync(Bound);
        await Eventually.HoldsAsync(() => silence.ArmedTimers == 1, $"The child did not wait to read after {frames} frames of the transaction.");
        var length = buffer.Length;
        var pieces = buffer.Pieces.Count;
        link.Release();
        var written = await inserting;
        await child.WaitForPositionAsync(written.Position, Bound);

        Assert.Equal(link.EffectsBeforeStop, length);
        Assert.InRange(pieces, (int)((length + Piece - 1) / Piece), int.MaxValue);
        ExpectSame(written.Piece, child);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        Assert.Equal(TransactionAssembler.KeptPieces, buffer.Pieces.Count);
        ExpectAtRest(child, allocator);
    }

    // A transaction of 1 MiB and the last one given arrive back to back, and then the stream pauses: the connection keeps
    // the first four pieces of the stream, the other pieces are let go of, and the charge of the child is its inventory.
    [Theory]
    [InlineData(LastEnum.OneFrame)]
    [InlineData(LastEnum.FourPieces)]
    [InlineData(LastEnum.FourPiecesAndAByte)]
    public async Task A_stream_ending_with_a_transaction_of_one_frame_four_pieces_or_one_byte_more_keeps_the_first_four_pieces_of_the_stream(LastEnum last)
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            AfterChildApplicationSuspended = () => suspended.TrySetResult(),
        });
        var buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;

        TransferPiece[] kept;
        Written first;
        Written second;
        using (child.SuspendApplying())
        {
            first = await InsertAsync(master, Mebibyte);
            var overhead = (long)await link.AnnouncedAsync(PositionSequence.Of(first.Position)) - Mebibyte;
            var data = last switch
            {
                LastEnum.OneFrame => 1_000,
                LastEnum.FourPieces => (TransactionAssembler.KeptPieces * Piece) - overhead,
                _ => (TransactionAssembler.KeptPieces * Piece) - overhead + 1,
            };
            second = await InsertAsync(master, (int)data);
            Assert.Equal(data + overhead, (long)await link.AnnouncedAsync(PositionSequence.Of(second.Position)));

            await suspended.Task.WaitAsync(Bound);
            kept = WatchBeyondKept(buffer);
            await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                "No byte of the second transaction arrived while the first waited to be applied.");
        }

        await child.WaitForPositionAsync(second.Position, Bound);
        ExpectSame(first.Piece, child);
        ExpectSame(second.Piece, child);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.Equal(kept, buffer.Pieces);
        var held = ExpectAtRest(child, allocator);
        Assert.Equal(TransactionAssembler.KeptPieces, held.Arrays.Count(array => array.Owner == "TransferBuffer" && array.ElementType == typeof(byte)));
        Assert.Equal(0, Collect(_watched));
    }

    // Two transactions of 1 MiB arrive back to back, so that the second reuses the pieces of the first, and the
    // connection is cut inside the second, where the link stops the stream (StoppingLink.Cut): the second is not applied,
    // and no piece of either stays charged or reachable.
    [Fact]
    public async Task A_connection_cut_inside_the_second_of_two_transactions_arriving_back_to_back_returns_every_piece()
    {
        await using var master = await OpenAsync(64L * Segment, new CountingNativeAllocator(), listen: true);
        await using var link = StoppingLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            AfterChildApplicationSuspended = () => suspended.TrySetResult(),
        });
        var buffer = child.Follower!.Assembler.Large;
        var connection = child.Follower!.Link.Connection;
        link.Arm(master.Position.Sequence + 2, CutAt, bytes: 0);

        Written first;
        using (child.SuspendApplying())
        {
            first = await InsertAsync(master, Mebibyte);
            await InsertAsync(master, Mebibyte);
            await suspended.Task.WaitAsync(Bound);
            await Eventually.HoldsAsync(() => connection.HoldsFrame || connection.HoldsUnreceived,
                "No byte of the second transaction arrived while the first waited to be applied.");
        }

        await link.StoppedAsync();
        await Eventually.HoldsAsync(() => child.Position == first.Position && buffer.Length == link.EffectsBeforeStop,
            $"The child did not apply the first transaction and put together the {CutAt} frames of the second before the stop.");
        Watch(buffer.Pieces);
        link.Cut();

        await child.FollowingTask!.WaitAsync(Bound);

        Assert.Equal(first.Position, child.Position);
        Assert.True(_watched.Count > 4 * TransactionAssembler.KeptPieces, $"At the cut the connection held {_watched.Count / 2} pieces.");
        var held = ExpectAtRest(child, allocator);
        Assert.DoesNotContain(held.Arrays, array => array.Owner == "TransferBuffer");
        Assert.Equal(0, Collect(_watched));
    }

    public enum LastEnum
    {
        OneFrame,
        FourPieces,
        FourPiecesAndAByte,
    }

    private readonly record struct Written(PieceSchema.Piece Piece, LatticePosition Position);

    // Inserts a piece of patterned data of the length given on the master, without waiting for the child.
    private async Task<Written> InsertAsync(EngineDatabase master, int data)
    {
        var piece = Patterned(++_ids, data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);

        return new Written(piece, written.Position);
    }

    private async Task<(Written First, Written Second)> InsertTwoAsync(EngineDatabase master, int first, int second) =>
        (await InsertAsync(master, first), await InsertAsync(master, second));

    // The first pieces of the buffer, those it keeps, and a weak reference to every piece beyond them and to its bytes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TransferPiece[] WatchBeyondKept(TransferBuffer buffer)
    {
        Assert.True(buffer.Pieces.Count > TransactionAssembler.KeptPieces, $"The first transaction took {buffer.Pieces.Count} pieces.");
        Watch(buffer.Pieces.Skip(TransactionAssembler.KeptPieces).ToList());

        return [.. buffer.Pieces.Take(TransactionAssembler.KeptPieces)];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Watch(IReadOnlyList<TransferPiece> pieces)
    {
        foreach (var piece in pieces)
        {
            _watched.Add(new WeakReference(piece));
            _watched.Add(new WeakReference(piece.Bytes));
        }
    }

    private static void ExpectSame(PieceSchema.Piece piece, EngineDatabase node) =>
        Assert.True(piece.Data.AsSpan().SequenceEqual(node.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs.");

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
