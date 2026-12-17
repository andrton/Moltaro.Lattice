using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// Probes of the breaker, targets 1 and 2. A batch a child forwards refers to the roots its builder exported, a small
// one in one array and a large one in pieces of a transfer buffer. Its send is held at one place: before its first
// frame, before a frame that begins inside the large root, inside a frame at the end of the first piece of that root,
// before its last frame, and after its last frame while the reply arrives. There the connection is reset or the
// deadline passes with a later batch queued, the call is cancelled, a later batch is withdrawn, or the application
// disposes and uses its builder again.
// The outcome is the contract's (docs/design/milestone-1-engine-contract.md, "A write through a child"), the master
// holds every byte of each member or none, and the child returns to rest with the roots let go.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class BatchSendBoundaryProbes
{
    private const string BeforeFirstFrame = "before the first frame";

    private const string FrameInsideRoot = "a frame boundary inside a root";

    private const string PieceInsideFrame = "a piece boundary inside a frame";

    private const string BeforeLastFrame = "before the last frame";

    private const string ReplyDuringSend = "the reply during the send";

    private const int Small = 1_000;

    private const int Large = 150_000;

    private const int FrameBytes = Protocol.MaxDataPayload;

    private readonly ControlledTime _time = new();

    private readonly HeldEngineCallback _held = new();

    private string _point = "";

    // The length of the small root, and of the large root and its first piece, which the request of the batch sends last.
    private long _smallRoot;

    private long _largeRoot;

    private long _firstPiece;

    // Where the send of the batch stops, known from its first frame: the index of the frame, the bytes of that frame
    // passed to the socket first, and whether the stop comes once the whole frame is passed.
    private long _body = -1;

    private int _stopFrame = -1;

    private int _stopOffset;

    private bool _afterFrame;

    private int _requestFrames;

    private bool _holdRemainder;

    [Theory]
    [InlineData(BeforeFirstFrame, "reset")]
    [InlineData(BeforeFirstFrame, "cancel")]
    [InlineData(BeforeFirstFrame, "withdrawal")]
    [InlineData(BeforeFirstFrame, "deadline")]
    [InlineData(FrameInsideRoot, "reset")]
    [InlineData(FrameInsideRoot, "cancel")]
    [InlineData(FrameInsideRoot, "withdrawal")]
    [InlineData(FrameInsideRoot, "deadline")]
    [InlineData(PieceInsideFrame, "reset")]
    [InlineData(PieceInsideFrame, "cancel")]
    [InlineData(PieceInsideFrame, "withdrawal")]
    [InlineData(PieceInsideFrame, "deadline")]
    [InlineData(BeforeLastFrame, "reset")]
    [InlineData(BeforeLastFrame, "cancel")]
    [InlineData(BeforeLastFrame, "withdrawal")]
    [InlineData(BeforeLastFrame, "deadline")]
    [InlineData(ReplyDuringSend, "reset")]
    [InlineData(ReplyDuringSend, "cancel")]
    [InlineData(ReplyDuringSend, "withdrawal")]
    [InlineData(ReplyDuringSend, "deadline")]
    public async Task A_forwarded_batch_ended_at_a_place_of_its_send_has_the_outcome_of_the_contract_and_its_child_returns_to_rest(
        string point, string end)
    {
        _point = point;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        await using var child = await OpenChildAsync(link.Address, allocator);
        var idle = ExpectAtRest(child, allocator).Charged;
        PieceSchema.Piece[] members = [Patterned(2, Small), Patterned(3, Large)];
        using var token = new CancellationTokenSource();
        var batch = Build(child, members);
        var roots = Watch(batch);
        var builder = child.Budget.Charged - idle;

        Task<LatticeWriteResult> writing;
        using (_held)
        {
            writing = batch.CommitAsync(token.Token).AsTask();
            await ReachedAsync(writing, child, builder);
            var later = end is "reset" or "deadline" ? QueueLaterBatch(child, roots) : null;

            switch (end)
            {
                case "reset":
                    link.Cut();
                    break;
                case "cancel":
                    await token.CancelAsync();
                    break;
                case "withdrawal":
                    await WithdrawLaterBatchAsync(child);
                    break;
                default:
                    _time.Advance(ForwardingDeadline.Interval);
                    _time.DeliverDueTimers();
                    break;
            }

            if (end is "reset" or "deadline" && point != ReplyDuringSend)
            {
                // The final byte was admitted only once the last frame was: before it the master cannot have executed it.
                var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
                Assert.Equal(point == BeforeLastFrame ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable, failure.Error);
            }

            if (later is not null)
            {
                // A batch still queued was never sent.
                var failure = await Assert.ThrowsAsync<LatticeException>(() => later.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            }
        }

        if (end is "reset" or "deadline")
        {
            await child.FollowingTask!.WaitAsync(Bound);
        }

        if (writing.Status == TaskStatus.RanToCompletion || end is "cancel" or "withdrawal")
        {
            var written = await writing.WaitAsync(Bound);
            Assert.True(written.Position.Sequence <= master.Position.Sequence);
            ExpectWhole(master, members);
            if (end is "cancel" or "withdrawal")
            {
                await ReplicationNodes.WaitForAcknowledgementAsync(master, _time);
                ExpectWhole(child, members);
            }
        }
        else
        {
            Assert.All(members, member => Assert.Null(master.Set<PieceSchema.Piece>().Get(member.Id)));
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(6L));
        ExpectAtRest(child, allocator);
        Assert.Equal(0, Collect(roots));
        GC.KeepAlive(batch);
    }

    // The application disposes the builder as soon as its commit returns, and at the hold commits it again, adds to it
    // and disposes it again: the request sends the roots exported at Add, byte for byte.
    [Theory]
    [InlineData(BeforeFirstFrame)]
    [InlineData(FrameInsideRoot)]
    [InlineData(PieceInsideFrame)]
    [InlineData(BeforeLastFrame)]
    [InlineData(ReplyDuringSend)]
    public async Task A_builder_disposed_and_used_again_at_a_place_of_its_send_changes_no_byte_of_its_request(string point)
    {
        _point = point;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var allocator = new CountingNativeAllocator();
        await using var child = await OpenChildAsync(master.ListenUri!, allocator);
        var idle = ExpectAtRest(child, allocator).Charged;
        PieceSchema.Piece[] members = [Patterned(2, Small), Patterned(3, Large)];
        var batch = Build(child, members);
        var roots = Watch(batch);
        var builder = child.Budget.Charged - idle;

        Task<LatticeWriteResult> writing;
        using (_held)
        {
            writing = batch.CommitAsync().AsTask();
            batch.Dispose();
            await ReachedAsync(writing, child, builder);

            Assert.Throws<InvalidOperationException>(() => batch.CommitAsync());
            Assert.Throws<InvalidOperationException>(() => batch.Insert(Patterned(4, Large)));
            batch.Dispose();

            // What the application gave the batch changes after its Add: the export is what is sent.
            foreach (var member in members)
            {
                member.Data.AsSpan().Fill(0xEE);
            }
        }

        await writing.WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master, _time);
        PieceSchema.Piece[] sent = [Patterned(2, Small), Patterned(3, Large)];
        ExpectWhole(master, sent);
        ExpectWhole(child, sent);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(4L));
        ExpectAtRest(child, allocator);
        Assert.Equal(0, Collect(roots));
        GC.KeepAlive(batch);
    }

    private Task<EngineDatabase> OpenChildAsync(Uri address, CountingNativeAllocator allocator) =>
        ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = address,
            SlowPeerTimeout = ForwardingDeadline.Interval,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            DeliveryTime = _time,
            ChildSocketSend = SendAsync,
        });

    private ILatticeWriteBatch Build(EngineDatabase child, PieceSchema.Piece[] members)
    {
        var batch = child.CreateWriteBatch();
        foreach (var member in members)
        {
            batch.Insert(member);
        }

        var operations = ((WriteBatch)batch).OperationArray;
        _smallRoot = operations[0].Root.Length;
        var large = operations[1].Root;
        _largeRoot = large.Length;
        _firstPiece = large.First.Length;
        Assert.False(large.IsSingleSegment);
        return batch;
    }

    // Waits until the send is held at its place, and checks the place and what the child charges there: before the
    // reply the builder's charge and the head of the request, after it the whole request, which its sender still owns.
    private async Task ReachedAsync(Task<LatticeWriteResult> writing, EngineDatabase child, long builder)
    {
        if (_point == ReplyDuringSend)
        {
            await _held.ReachedAsync();
            await writing.WaitAsync(Bound);
            await Eventually.HoldsAsync(() =>
            {
                var held = child.InspectHeld();
                return held.Charged == Inventory(held) + held.Headroom + _body;
            }, "While its sender still owns the request after the reply, the child does not charge exactly its body.");
            return;
        }

        await _held.ReachedAsync(writing);
        var largeStart = sizeof(ulong) + _body - _largeRoot;
        Assert.InRange(FrameBytes, largeStart + 1, largeStart + _largeRoot - 1);
        Assert.NotEqual(0, (largeStart + _firstPiece) % FrameBytes);

        var at = child.InspectHeld();
        Assert.Equal(Inventory(at) + at.Headroom + builder + _body - _largeRoot - _smallRoot, at.Charged);
    }


    // A later batch with a large root is queued behind the held one and withdrawn by its token: its charge and its roots
    // go at once, while the sender still holds the first.
    private static async Task WithdrawLaterBatchAsync(EngineDatabase child)
    {
        var before = child.Budget.Charged;
        using var later = new CancellationTokenSource();
        var batch = child.CreateWriteBatch();
        batch.Insert(Patterned(5, Large));
        var roots = Watch(batch);
        var withdrawn = batch.CommitAsync(later.Token).AsTask();
        await later.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound));
        Assert.Equal(before, child.Budget.Charged);
        Assert.Equal(0, Collect(roots));
        GC.KeepAlive(batch);
    }

    // A later batch with a large root queued behind the held one, whose roots are watched with those given.
    private static Task<LatticeWriteResult> QueueLaterBatch(EngineDatabase child, List<WeakReference> roots)
    {
        var batch = child.CreateWriteBatch();
        batch.Insert(Patterned(6, Large));
        roots.AddRange(Watch(batch));
        return batch.CommitAsync().AsTask();
    }

    // The socket sends of the child: the frames of the first request pass until the place, where the send is held.
    private async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (_holdRemainder)
        {
            _holdRemainder = false;
            await _held.HoldAsync();
            return await SendAllAsync(socket, bytes, cancellationToken);
        }

        var frames = WireFrame.TakeAll(bytes.Span);
        var place = frames.FindIndex(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.CorrelationId == 1);
        if (place < 0)
        {
            return await SendAllAsync(socket, bytes, cancellationToken);
        }

        if (_requestFrames == 0)
        {
            _body = (long)BinaryPrimitives.ReadUInt64LittleEndian(frames[place].Payload);
            PlaceStop();
        }

        if (_requestFrames++ != _stopFrame)
        {
            return await SendAllAsync(socket, bytes, cancellationToken);
        }

        if (_afterFrame)
        {
            var sent = await SendAllAsync(socket, bytes, cancellationToken);
            await _held.HoldAsync();
            return sent;
        }

        if (_stopOffset == 0)
        {
            await _held.HoldAsync();
            return await SendAllAsync(socket, bytes, cancellationToken);
        }

        var count = frames.Take(place).Sum(frame => frame.Bytes.Length) + _stopOffset;
        await LoopbackLink.SendAsync(socket, bytes[..count], cancellationToken);
        _holdRemainder = true;
        return count;
    }

    private void PlaceStop()
    {
        var frames = (int)((sizeof(ulong) + _body + FrameBytes - 1) / FrameBytes);
        var boundary = sizeof(ulong) + _body - _largeRoot + _firstPiece;
        (_stopFrame, _stopOffset, _afterFrame) = _point switch
        {
            BeforeFirstFrame => (0, 0, false),
            FrameInsideRoot => (1, 0, false),
            PieceInsideFrame => ((int)(boundary / FrameBytes), WireFrame.HeaderSize + (int)(boundary % FrameBytes), false),
            BeforeLastFrame => (frames - 1, 0, false),
            _ => (frames - 1, 0, true),
        };
    }

    private static async ValueTask<int> SendAllAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
        return bytes.Length;
    }

    private static void ExpectWhole(EngineDatabase node, PieceSchema.Piece[] members)
    {
        foreach (var member in members)
        {
            var stored = node.Set<PieceSchema.Piece>().Get(member.Id);
            Assert.NotNull(stored);
            Assert.True(member.Data.AsSpan().SequenceEqual(stored.Data), $"The data of the piece {member.Id} differs.");
        }
    }

    // A weak reference to every array of the roots the builder exported.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> Watch(ILatticeWriteBatch batch)
    {
        var watched = new List<WeakReference>();
        foreach (var operation in ((WriteBatch)batch).OperationArray)
        {
            foreach (var memory in operation.Root)
            {
                Assert.True(MemoryMarshal.TryGetArray(memory, out var segment));
                watched.Add(new WeakReference(segment.Array));
            }
        }

        return watched;
    }

    private static int Collect(List<WeakReference> arrays)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        return arrays.Count(array => array.IsAlive);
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
