using System.Globalization;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Measurements.Allocation;
using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes;

// The scenario index-leaves: how full the leaves of the secondary indexes of the reference fixture are, and
// what that does to the nodes they hold and to what a batch reserves (docs/design/ordered-index.md, "Writes"
// and "The reservation"). In-process, on the engine side of the memory gate: EngineSide, its settle and
// EngineFootprint, with a counting allocator.
// - First, before anything else of the process, the memory run of the gate for the engine side (MemoryRun,
//   with its warm-up and its baseline): the retained footprint after load by component.
// - After load and the settle: for each secondary index its nodes, leaves and height, and its leaf fill, the
//   bytes its leaves hold in entries and their offsets over its leaves times the bytes a leaf holds.
// - The churn trace of the gate (RoundTripChurn) run whole twice, each change a single write, a settle after
//   each pass: the same figures of every index, and the segments the counting allocator granted in the pass.
// - On a second load of the fixture, the reservation of a batch of 1,000, 10,000 and 100,000 new users in
//   the pool of each index of User: each index reserves the inserts alone, as the hold that prepares the
//   batch has it reserve them, and the nodes its pool holds then are counted and given back, the standing
//   reserve taken again. Beside the count, what the written proof gives for the same tree: the lesser bound
//   the pool holds under the leaf term of before the run lengths over the leaves' bytes alone, the same with
//   the run lengths the tree holds, and the leaf term that counts them, so that a rise against an engine that
//   keeps no record of a run splits into its three causes in that order.
// - On the same database, 20,000 cycles of the write trace, each call awaited before the next: the nodes of
//   Group.ByName after the load and every 2,500 cycles.
// Every figure is of a deterministic run. The same source builds against an engine that keeps no record of a
// run, whose tree reports a node as its level and its items alone; its leaves then count no run length. A
// run takes about three minutes on the development machine.
internal static class IndexLeavesScenario
{
    public const string Name = "index-leaves";

    // The batches of new users.
    private static readonly int[] Batches = [1_000, 10_000, 100_000];

    // The cycles of the write trace, and how often Group.ByName is counted.
    private const int Cycles = 20_000;

    private const int CyclesPerReport = 2_500;

    // The collections that settle the managed heap at most, as the manifests of the gate give them.
    private const int MostCollections = 10;

    public static async Task<IReadOnlyList<string>> RunAsync()
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);
        var digest = ReferenceFixture.Digest(ReferenceFixture.Generate(schema));
        var memory = await MemoryRun.RunAsync(EngineSide.SideName, digest, MostCollections, CancellationToken.None);
        var footprint = memory.Points[0].Footprint(EngineSide.SideName);
        var lines = new List<string>
        {
            $"Fixture: the full form, seed {ReferenceFixture.Seed}, digest {digest}",
            "",
            $"The memory run of the gate, the engine side after load: retained {Bytes(footprint.TotalBytes)}: {string.Join(", ", footprint.Components.Select(component => $"{component.Kind} {Bytes(component.Bytes)}"))}",
            "",
        };

        await LoadAndChurnAsync(schema, lines);
        lines.Add("");
        await ReserveAndWriteAsync(schema, lines);

        return lines;
    }

    private static async Task LoadAndChurnAsync(LatticeSchema schema, List<string> lines)
    {
        var allocator = new CountingAllocator();

        await using var side = await EngineSide.LoadAsync(schema, ReferenceFixture.Generate(schema), new EngineTestInputs { Allocator = allocator }, CancellationToken.None);

        await side.SettleAsync(CancellationToken.None);

        lines.Add($"After load and the settle: {Segments(side, allocator)}");
        Shapes(side, lines);

        for (var pass = 1; pass <= 2; pass++)
        {
            var granted = allocator.Snapshot().Allocations;

            foreach (var change in RoundTripChurn.Changes(schema, ReferenceFixture.Generate(schema)))
            {
                await side.WriteAsync([change], CancellationToken.None);
            }

            await side.SettleAsync(CancellationToken.None);

            lines.Add("");
            lines.Add($"After pass {pass} of the churn trace and the settle: {allocator.Snapshot().Allocations - granted} segments granted in the pass; {Segments(side, allocator)}");
            Shapes(side, lines);
        }
    }

    private static async Task ReserveAndWriteAsync(LatticeSchema schema, List<string> lines)
    {
        await using var side = await EngineSide.LoadAsync(schema, ReferenceFixture.Generate(schema), new EngineTestInputs(), CancellationToken.None);

        await side.SettleAsync(CancellationToken.None);

        lines.Add("The reservation of a batch of new users, after a second load and the settle: for each index of User, the nodes its pool holds while the inserts wait, a user; the need and the bound by levels the pool counts; and the lesser bound by the leaf term of before the run lengths over the bytes alone, with the run lengths, and by the leaf term that counts them");

        foreach (var users in Batches)
        {
            var total = 0L;

            foreach (var reservation in InStep(side, parts => Reservations(parts, users)))
            {
                total += reservation.Held;
                lines.Add($"{ReadSeries.Number(users)} users, User.{reservation.Index}: {Held(reservation.Held, users)}; need {ReadSeries.Number(reservation.Need)}, bound by levels {ReadSeries.Number(reservation.Bound)}; the terms {Held(reservation.OldOverBytes, users)}, {Held(reservation.OldWithRuns, users)}, {Held(reservation.New, users)}");
            }

            lines.Add($"{ReadSeries.Number(users)} users, the three indexes: {Held(total, users)}");
        }

        lines.Add("");

        var trace = new WriteTrace(schema, ReferenceFixture.Generate(schema));
        var reports = new List<string> { $"after load {ReadSeries.Number(GroupByNameNodes(side))}" };

        for (var cycle = 0; cycle < Cycles; cycle++)
        {
            foreach (var call in trace.Cycle(cycle))
            {
                await side.WriteAsync(call.Changes, CancellationToken.None);
            }

            if ((cycle + 1) % CyclesPerReport == 0)
            {
                reports.Add($"{ReadSeries.Number(cycle + 1)} cycles {ReadSeries.Number(GroupByNameNodes(side))}");
            }
        }

        lines.Add($"Group.ByName through {ReadSeries.Number(Cycles)} cycles of the write trace, nodes: {string.Join("; ", reports)}");
    }

    // The nodes, leaves, height and leaf fill of every secondary index of the side, and the nodes of them all.
    private static void Shapes(EngineSide side, List<string> lines)
    {
        var shapes = InStep(side, parts => parts.Tables.InSchemaOrder.SelectMany(table => ShapesOf(table.EntityType.Name, table.Indexes.ToArray())).ToList());

        foreach (var shape in shapes)
        {
            lines.Add($"{shape.Index}: {ReadSeries.Number(shape.Nodes)} nodes, {ReadSeries.Number(shape.Leaves)} leaves, height {shape.Height}, leaf fill {(shape.Fill * 100).ToString("F1", CultureInfo.InvariantCulture)}%");
        }

        lines.Add($"the secondary indexes: {ReadSeries.Number(shapes.Sum(shape => shape.Nodes))} nodes");
    }

    private static IEnumerable<(string Index, int Nodes, int Leaves, int Height, double Fill)> ShapesOf(string entityType, SecondaryIndex[] indexes)
    {
        foreach (var index in indexes)
        {
            var nodes = Nodes(index);
            var leaves = nodes.Where(node => node.Level == 0).ToList();
            var height = nodes.Count == 0 ? 0 : nodes.Max(node => node.Level) + 1;
            var fill = leaves.Count == 0 ? 0 : leaves.Sum(leaf => (double)leaf.Bytes) / ((long)leaves.Count * Capacity(index.Layout));

            yield return ($"{entityType}.{index.Definition.Name}", nodes.Count, leaves.Count, height, fill);
        }
    }

    // For each index of User, what its pool holds while the inserts given wait, and the bounds beside it.
    private static List<Reservation> Reservations(DatabaseParts parts, int inserts)
    {
        var reservations = new List<Reservation>();
        var table = parts.Tables.InSchemaOrder.Single(table => table.EntityType.Name == "User");

        foreach (var index in table.Indexes)
        {
            var tree = index.Tree;
            var nodes = Nodes(index);
            var room = tree.Height == 0 ? 0 : Math.Max(0, index.Layout.LeastSeparators - nodes[0].Items);
            var need = NodePool.Need(tree.Height, room, index.Layout.LeastSeparators, inserts, removes: 0);
            var reserve = NodePool.Need(tree.Height, room, index.Layout.LeastSeparators, inserts: 1, removes: 1);
            var bound = tree.BoundsOf(inserts, removes: 0).Nodes;

            // What the pool holds while the inserts wait: what the hold that prepares the batch reserves,
            // given back as a withdrawal gives it, and the standing reserve taken again.
            if (!index.TryReserve(inserts, removes: 0))
            {
                throw new InvalidOperationException($"The pool of User.{index.Definition.Name} could not reserve {inserts} inserts.");
            }

            var held = tree.ReservedNodes;

            index.Release(inserts, removes: 0);
            index.TopUp();

            long Pool(bool runs, int leafGain) => Math.Max(reserve, Math.Min(need, Bound(index, nodes, runs, leafGain, inserts)));

            reservations.Add(new Reservation(index.Definition.Name, held, need, bound, Pool(runs: false, leafGain: 1), Pool(runs: true, leafGain: 1), Pool(runs: true, leafGain: 2)));
        }

        return reservations;
    }

    // The bound by levels of the inserts given from the tree whose nodes are given, as NodePool.Bounds counts
    // it (docs/design/ordered-index.md, "The reservation"): a node's progress from its bytes, c - min(c, the
    // widest items it takes before it may not fit one more), and with runs the run length of a leaf up to the
    // credit beside it; the last leaf's second credit at the leaves. A level of credit c that gets k inserts
    // splits at most min(k, (P + g k) / (c + g)) times, g one for an inner level and for the leaves under the
    // term of before the run lengths, two for the leaves under the term that counts them.
    private static long Bound(SecondaryIndex index, List<(int Level, int Bytes, int Items, int RunLength)> nodes, bool runs, int leafGain, long inserts)
    {
        var (leafCredit, innerCredit) = index.Tree.Credits;
        var leafWidest = index.Layout.WidestEntryBytes + OffsetBytes(index.Layout);
        var capacity = Capacity(index.Layout);
        var height = nodes.Count == 0 ? 0 : nodes.Max(node => node.Level) + 1;
        var progress = new long[height];

        foreach (var node in nodes)
        {
            var leaf = node.Level == 0;
            var credit = leaf ? leafCredit : innerCredit;
            var widest = leaf ? leafWidest : leafWidest + IndexLayout.ChildBytes;
            var used = leaf ? node.Bytes : node.Bytes + IndexLayout.ChildBytes;
            var room = capacity - used;

            progress[node.Level] += room >= credit * widest ? 0 : credit - Math.Min(credit, room / widest);

            if (leaf && runs)
            {
                progress[0] += Math.Min(node.RunLength, leafCredit);
            }
        }

        var splits = 0L;
        var arriving = inserts;

        for (var level = 0; arriving > 0; level++)
        {
            var credit = level == 0 ? leafCredit : innerCredit;
            var made = level < height ? progress[level] : 0;
            var gain = level == 0 ? leafGain : 1;

            if (level == 0)
            {
                made += leafCredit;
            }

            if (made < arriving * credit)
            {
                arriving = (made + (gain * arriving)) / (credit + gain);
            }

            splits += arriving;
        }

        return inserts + (2 * splits);
    }

    // Every live node of the index, its level, the bytes of its entries or separators with their offsets and
    // the child after each separator, the first child aside, its items and the run length of its record.
    private static List<(int Level, int Bytes, int Items, int RunLength)> Nodes(SecondaryIndex index)
    {
        var offset = OffsetBytes(index.Layout);
        var nodes = new List<(int Level, int Bytes, int Items, int RunLength)>();

        foreach (var node in index.Tree.Nodes())
        {
            var child = node.Level == 0 ? 0 : IndexLayout.ChildBytes;

            nodes.Add((node.Level, node.Items.Sum(item => item.Length + offset + child), node.Items.Count, RunLengthOf(node)));
        }

        return nodes;
    }

    // The run length of a node as the tree reports it, after its level and its items; an engine that keeps no
    // record of a run reports the two alone, and its nodes count none.
    private static int RunLengthOf(object node) => node is ITuple { Length: 3 } tuple ? (int)tuple[2]! : 0;

    private static int GroupByNameNodes(EngineSide side) =>
        InStep(side, parts => Nodes(parts.Tables.InSchemaOrder.Single(table => table.EntityType.Name == "Group").Indexes.ToArray().Single(index => index.Definition.Name == "ByName")).Count);

    // Runs the step given under the lock of the writes, between two writes, as the settle runs maintenance,
    // and returns what it gives; the side has no write in flight, so the step is entered at the first try or
    // after the writes that complete.
    private static T InStep<T>(EngineSide side, Func<DatabaseParts, T> step)
    {
        T result = default!;

        while (!side.Database.TryRunMaintenanceStep(parts => result = step(parts)))
        {
            Thread.Yield();
        }

        return result;
    }

    private static string Segments(EngineSide side, CountingAllocator allocator) =>
        $"{side.Database.Counters.Arena.Segments} segments held, {Bytes(allocator.Snapshot().Held)} granted";

    // The bytes a leaf holds for its entries and their offsets, and the bytes of an offset.
    private static int Capacity(IndexLayout layout) => layout.PayloadBytes - NodeHeader.Size;

    private static int OffsetBytes(IndexLayout layout) => layout.HasText ? IndexLayout.OffsetBytes : 0;

    // Nodes a user, and the nodes.
    private static string Held(long nodes, int users) =>
        $"{(nodes / (double)users).ToString("F2", CultureInfo.InvariantCulture)} ({ReadSeries.Number(nodes)} nodes)";

    private static string Bytes(long bytes) => ReadSeries.Number(bytes);

    // What the pool of one index holds for the inserts of a batch, and the bounds beside it: the need, the bound
    // by levels the pool counts, and the lesser bound under each term of the proof.
    private sealed record Reservation(string Index, long Held, long Need, long Bound, long OldOverBytes, long OldWithRuns, long New);
}
