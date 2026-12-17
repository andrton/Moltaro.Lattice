using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// Probes of the breaker, target 5. A batch's request holds what it writes, the heads of its members and the commands of
// an update, and refers to the roots, and its frames are cut at fixed places of the whole (OutgoingMessage.CopyFrame).
// The end of the first frame is moved byte by byte from the end of one root, across the head of the next member, into
// its root; and an update whose commands are longer than a frame lies between two roots, so that the pieces of what the
// request writes end where no frame does. Every byte arrives on both nodes, and the request holds arrays of what it
// writes and the length prefix only.
public sealed class BatchFrameCutProbes
{
    private const int FrameBytes = Protocol.MaxDataPayload;

    private const int Next = 1_000;

    private const int Calibration = 60_000;

    private long _body;

    private long _held;

    private long _ids = 100;

    [Fact]
    public async Task Every_byte_of_a_batch_arrives_when_its_first_frame_ends_at_each_byte_of_the_head_of_a_member()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await OpenChildAsync(master);

        // The head of the batch and of the first member, and the head of the next member, from two batches.
        var (one, roots) = await CommitAsync(master, child, [Calibration]);
        var (two, rootsOfTwo) = await CommitAsync(master, child, [Calibration, Next]);
        var beforeFirstRoot = one - roots;
        var nextHead = two - rootsOfTwo - beforeFirstRoot;
        Assert.InRange(nextHead, 1, 256);

        // The data of the first member whose root ends where the first frame does; a byte of data is a byte of its root.
        var atBoundary = Calibration + FrameBytes - sizeof(ulong) - beforeFirstRoot - roots;
        for (var shift = -nextHead - 16; shift <= 16; shift++)
        {
            await CommitAsync(master, child, [(int)(atBoundary + shift), Next]);
        }
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(30_000)]
    [InlineData(64_000)]
    [InlineData(65_600)]
    [InlineData(140_000)]
    public async Task Every_byte_of_a_batch_arrives_when_an_update_longer_than_a_frame_lies_between_two_roots(int first)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await OpenChildAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);

        foreach (var commands in new[] { FrameBytes - 100, FrameBytes + 1, (2 * FrameBytes) + 17 })
        {
            var inserted = Patterned(++_ids, first);
            var last = Patterned(++_ids, Next);
            var data = Patterned(1, commands).Data!;
            var batch = child.CreateWriteBatch();
            batch.Insert(inserted);
            var update = child.Set<PieceSchema.Piece>().CreateUpdate(1L);
            update.Assign("Data", data);
            batch.Update(update);
            batch.Insert(last);
            var referred = ((WriteBatch)batch).OperationArray[0].Root.Length + ((WriteBatch)batch).OperationArray[2].Root.Length;

            var written = await batch.CommitAsync().AsTask().WaitAsync(Bound);

            await child.WaitForPositionAsync(written.Position, Bound);
            foreach (var node in new[] { master, child })
            {
                ExpectSame(inserted, node);
                ExpectSame(last, node);
                Assert.True(data.AsSpan().SequenceEqual(node.Set<PieceSchema.Piece>().Get(1L)?.Data), "The data of the update differs.");
            }

            Assert.Equal(sizeof(ulong) + Volatile.Read(ref _body) - referred, Volatile.Read(ref _held));
        }
    }

    private Task<EngineDatabase> OpenChildAsync(EngineDatabase master) =>
        ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
            {
                Volatile.Write(ref _body, call.Request.BodyLength);
                Volatile.Write(ref _held, call.Request.HeldBytes);
            },
        });

    // Commits a batch of inserts of the data lengths given, checks every byte of them on both nodes and the arrays of
    // its request, and returns the body of the request and the length of the roots it refers to.
    private async Task<(long Body, long Roots)> CommitAsync(EngineDatabase master, EngineDatabase child, int[] lengths)
    {
        var members = lengths.Select(length => Patterned(++_ids, length)).ToArray();
        var batch = child.CreateWriteBatch();
        foreach (var member in members)
        {
            batch.Insert(member);
        }

        var roots = 0L;
        foreach (var operation in ((WriteBatch)batch).OperationArray[..members.Length])
        {
            roots += operation.Root.Length;
        }

        var written = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        foreach (var member in members)
        {
            ExpectSame(member, master);
            ExpectSame(member, child);
        }

        var body = Volatile.Read(ref _body);
        Assert.Equal(sizeof(ulong) + body - roots, Volatile.Read(ref _held));
        return (body, roots);
    }

    private static void ExpectSame(PieceSchema.Piece piece, EngineDatabase node) =>
        Assert.True(piece.Data.AsSpan().SequenceEqual(node.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs.");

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
