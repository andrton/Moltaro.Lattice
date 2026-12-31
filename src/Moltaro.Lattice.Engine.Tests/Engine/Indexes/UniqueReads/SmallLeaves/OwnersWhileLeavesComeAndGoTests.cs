using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// Beside one writer that never pauses and whose few batches split, merge and empty the leaves about the number read (Crowd),
// every read on the master and on a child that applies answers what was so at a position from the one its node had when it
// began to the one it had when it ended. LATTICE_LEAF_WRITES, LATTICE_LEAF_SEEDS and LATTICE_LEAF_FIRST_SEED size a long run.
public sealed class OwnersWhileLeavesComeAndGoTests(ITestOutputHelper output)
{
    private const int ReadersOfANode = 2;

    private const int Stretch = 40;

    private static readonly int Writes = LongRun.Number("LATTICE_LEAF_WRITES", 1_500);

    private static readonly int Seeds = LongRun.Number("LATTICE_LEAF_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_LEAF_FIRST_SEED", 1);

    [Fact]
    public async Task Read_by_a_unique_value_answers_what_was_so_at_a_position_during_it()
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            await RunAsync(seed);
        }
    }

    private async Task RunAsync(int seed)
    {
        await using var nodes = await LeafNodes.OpenAsync("child");
        var random = new Random(seed);
        var crowd = new Crowd(nodes.Master, random, Writes);
        var readers = new[] { nodes.Master, nodes.Child! }
            .SelectMany(node => Enumerable.Range(0, ReadersOfANode).Select(number => new Reader(crowd, node, ReferenceEquals(node, nodes.Master) ? "master" : "child", (seed * 100) + number)))
            .ToList();

        await ReadersAndWriter.RunAsync(readers.Count, number => readers[number].Read, async () =>
        {
            for (var write = 0; write < Writes; write++)
            {
                if (write % Stretch == 0)
                {
                    var separators = LeafSchema.TreeOf(nodes.Master).Separators;
                    crowd.Focus = separators.Count > 0 && random.Next(5) > 0 ? separators[random.Next(separators.Count)] : random.Next(1, Crowd.Numbers + 1);
                }

                await crowd.WriteAsync();
            }

            await nodes.Child!.WaitForPositionAsync(nodes.Master.Position, Bound);
        });

        foreach (var reader in readers)
        {
            output.WriteLine($"Seed {seed}, the {reader.Node}: {reader.Reads} reads beside {Writes} writes; {reader.Raced} met a write that changed the owner, {reader.Absent} found nobody, "
                + $"{reader.AbsentWhileMoving} of them while the position moved.");
        }
    }

    private sealed class Reader(Crowd crowd, EngineDatabase node, string name, int seed)
    {
        private readonly Random _random = new(seed);

        public string Node => name;

        public long Reads { get; private set; }

        public long Raced { get; private set; }

        public long Absent { get; private set; }

        public long AbsentWhileMoving { get; private set; }

        public void Read()
        {
            var number = _random.Next(4) == 0 ? _random.Next(1, Crowd.Numbers + 1) : crowd.Focus;
            var form = BerthRead.Forms[_random.Next(BerthRead.Forms.Length)];
            var place = Crowd.PlaceOf(number);
            var before = (long)node.Position.Sequence;
            var answer = BerthRead.Of(node, form, number);
            var after = (long)node.Position.Sequence;

            Reads++;
            Raced += crowd.Owners.At(place, before) != crowd.Owners.At(place, after) ? 1 : 0;
            Absent += answer.Id == 0 ? 1 : 0;
            AbsentWhileMoving += answer.Id == 0 && before != after ? 1 : 0;

            Assert.True(crowd.Owners.Had(place, answer, before, after),
                $"{form} on the {name} answered {answer} for the number {number}, between position {before} and position {after} of the node. The number had {crowd.Owners.Describe(place, before, after)}.");
        }
    }
}
