using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// A write a child forwards allocates, both nodes counted, at most the pieces of its copies beyond what it allocates at
// no data: the request on the child (for a batch, the builder's export it refers to), the master's pieces of the
// request, and the child's pieces of a transaction beyond those its connection keeps. Each write is a whole replace
// of a Piece, in lock-step; a figure is the median of windows over the whole process, lengths and kinds interleaved.
[Collection<WholeProcessAllocationCollection>]
public sealed class ForwardedAllocationTests
{
    private const int Pieces = 32;

    private const int Warmups = 2;

    private const int Windows = 5;

    // A body that fills one frame with the length prefix before it.
    private const int OneFrame = Protocol.MaxDataPayload - sizeof(ulong);

    // The lengths of the data and the writes of a window at each, fewer for the longer.
    private static readonly (int Data, int Writes)[] Sizes =
    [
        (0, 1_024),
        (1_024, 1_024),
        (16 * 1_024, 256),
        (64 * 1_024, 128),
        (256 * 1_024, 32),
    ];

    // The writes made so far at each length, which choose the next piece and its version.
    private readonly long[] _turns = new long[Sizes.Length];

    // The body of the last request the child admitted.
    private long _body;

    [Fact(Skip = "The figures belong to the optimized build that ships; a Debug build allocates more on its asynchronous paths.",
        SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_forwarded_single_write_and_batch_of_one_member_allocate_at_most_the_pieces_of_their_copies_beyond_the_figure_at_no_data()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var stored = master.Set("Piece");
        for (var size = 0; size < Sizes.Length; size++)
        {
            for (var piece = 0; piece < Pieces; piece++)
            {
                await stored.InsertAsync(PieceSchema.RecordOf(stored.EntityType, IdOf(size, piece), 8, data: Sizes[size].Data));
            }
        }

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) => Volatile.Write(ref _body, call.Request.BodyLength),
        });
        await child.WaitForPositionAsync(master.Position, Bound);

        // The records are made with the schema the child received from its master, in two versions each, so that
        // every replace changes its piece.
        var pieces = child.Set("Piece");
        var versions = Sizes.Select((size, index) => new[]
        {
            Enumerable.Range(0, Pieces).Select(piece => Version(pieces, IdOf(index, piece), size.Data, count: 1)).ToArray(),
            Enumerable.Range(0, Pieces).Select(piece => Version(pieces, IdOf(index, piece), size.Data, count: -1)).ToArray(),
        }).ToArray();

        var figures = new Dictionary<(bool Batched, int Size), List<double>>();
        var bodies = new Dictionary<(bool Batched, int Size), long>();
        var runs = Sizes.SelectMany((_, size) => new[] { (Batched: false, Size: size), (Batched: true, Size: size) }).ToArray();
        for (var window = 0; window < Warmups + Windows; window++)
        {
            for (var turn = 0; turn < runs.Length; turn++)
            {
                var run = runs[(turn + window) % runs.Length];
                var figure = await RunAsync(child, versions[run.Size], run.Size, run.Batched);
                bodies[run] = Volatile.Read(ref _body);
                if (window >= Warmups)
                {
                    figures.TryAdd(run, []);
                    figures[run].Add(figure);
                }
            }
        }

        var report = string.Join("; ", figures.OrderBy(entry => entry.Key).Select(entry =>
            $"{(entry.Key.Batched ? "batch" : "single")} at {Sizes[entry.Key.Size].Data} B: {Median(entry.Value):F0}"));
        TestContext.Current.TestOutputHelper?.WriteLine($"Bytes per forwarded write, both nodes: {report}.");

        foreach (var batched in new[] { false, true })
        {
            var none = Median(figures[(batched, 0)]);
            for (var size = 1; size < Sizes.Length; size++)
            {
                var data = Sizes[size].Data;
                var body = bodies[(batched, size)];
                var export = MemberEstimate(child, versions[size][0][0]) - BatchInputCharge.PerMemberBytes;
                var copies = Copies(body, batched ? export : null);
                var margin = (data / 32) + 1024;
                var measured = Median(figures[(batched, size)]);
                Assert.True(measured <= none + copies + margin,
                    $"A forwarded {(batched ? "batch of one member" : "single write")} with {data} bytes of data allocates {measured:F0} bytes, " +
                    $"{measured - none:F0} beyond the {none:F0} bytes at no data, where the pieces of its copies are {copies} and the margin {margin}. " +
                    $"All figures: {report}.");
            }
        }
    }

    // The bytes of the pieces of the copies a write keeps, for its request of the body given:
    // - the request on the child, its body and length prefix; for a batch, the head of the request and the export of
    //   the root of its member, an array of its length up to a piece of a transfer, else whole pieces;
    // - the master's pieces of the request, its body and length prefix;
    // - the child's pieces of the transaction beyond those its connection keeps, counted from the body, which carries
    //   the root of the transaction; no length here lies near the end of a piece.
    // The other copies go into buffers that are reused and allocate nothing: the send buffer of the child's
    // connection and the receive buffer of the master's, the master's check of the root, its delivery blocks
    // (Engine.Delivery.DeliveryTail), and the child's pieces of a transaction within those kept. The margin covers
    // the headers of the arrays, the segments of the pieces and what grows with the data on a direct write.
    private static long Copies(long body, long? export)
    {
        var request = sizeof(ulong) + body;
        if (export is { } root)
        {
            var piecesOfExport = root <= TransferBuffer.PieceSize ? root : PiecesOf(root) * TransferBuffer.PieceSize;
            request = sizeof(ulong) + (body - root) + piecesOfExport;
        }

        var transaction = body <= OneFrame ? 0 : PiecesOf(body);
        var beyond = Math.Max(0, transaction - TransactionAssembler.KeptPieces) * TransferBuffer.PieceSize;
        return request + sizeof(ulong) + body + beyond;
    }

    private static long PiecesOf(long bytes) => (bytes + TransferBuffer.PieceSize - 1) / TransferBuffer.PieceSize;

    private static long IdOf(int size, int piece) => (size * 1_000) + piece + 1;

    private static LatticeRecord Version(ILatticeSet set, long id, int data, int count)
    {
        var record = PieceSchema.RecordOf(set.EntityType, id, 8, data: data);
        record["Count"] = count * (int)id;
        return record;
    }

    // The allocation of the whole process per write while the writes of a window at the length are forwarded, each a
    // replace of the next piece in the version it does not hold, single or as the one member of a batch.
    private async Task<double> RunAsync(ILatticeDatabase child, LatticeRecord[][] versions, int size, bool batched)
    {
        var set = child.Set("Piece");
        var writes = Sizes[size].Writes;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        for (var write = 0; write < writes; write++)
        {
            var turn = _turns[size]++;
            var record = versions[turn / Pieces % 2 == 0 ? 1 : 0][turn % Pieces];
            if (batched)
            {
                var batch = child.CreateWriteBatch();
                batch.Replace(record);
                await batch.CommitAsync();
            }
            else
            {
                await set.ReplaceAsync(record);
            }
        }

        var after = GC.GetTotalAllocatedBytes(precise: true);
        return (after - before) / (double)writes;
    }

    private static double Median(List<double> figures) => figures.Order().ElementAt(figures.Count / 2);
}
