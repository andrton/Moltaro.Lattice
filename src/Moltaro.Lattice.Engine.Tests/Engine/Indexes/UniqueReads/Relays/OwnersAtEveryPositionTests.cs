using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;

// While one writer hands values of unique indexes from entity to entity without a pause, every read by such a value on the
// master and on a child that applies answers what was so at a position from the one its node had when it began to the one it
// had when it ended. The values are the first of a leaf, whose owners lie on both sides of a separator that stays unless the
// slot is crowded, and one in the middle of a leaf. LATTICE_RELAY_WRITES, LATTICE_RELAY_SEEDS and LATTICE_RELAY_FIRST_SEED
// size a long run.
public sealed class OwnersAtEveryPositionTests(ITestOutputHelper output)
{
    private const int ReadersOfANode = 2;

    private static readonly int Writes = LongRun.Number("LATTICE_RELAY_WRITES", 2_000);

    private static readonly int Seeds = LongRun.Number("LATTICE_RELAY_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_RELAY_FIRST_SEED", 1);

    private static readonly Dictionary<string, RelayMoveEnum[]> Courses = new()
    {
        ["replacements"] = [RelayMoveEnum.PassByReplacements],
        ["deletes and inserts"] = [RelayMoveEnum.PassByDeleteAndInsert],
        ["swaps"] = [RelayMoveEnum.Swap, RelayMoveEnum.Rotate, RelayMoveEnum.PassByReplacements],
        ["free for one position"] = [RelayMoveEnum.LeaveFreeForOnePosition],

        // The neighbour of one slot can be the relay that stood at another one, which goes for good.
        ["everything"] = [.. Enum.GetValues<RelayMoveEnum>().Where(move => move != RelayMoveEnum.ShiftNeighbour)],
    };

    public static TheoryData<string> CourseNames => [.. Courses.Keys];

    [Theory]
    [MemberData(nameof(CourseNames))]
    public async Task Read_by_a_unique_value_answers_what_was_so_at_a_position_during_it(string moves)
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            await RunAsync(moves, seed);
        }
    }

    private async Task RunAsync(string moves, int seed)
    {
        // A label an entry holds whole, one at the limit of that, and one it holds the beginning of.
        var labelLength = new[] { 20, 64, 300 }[(seed + moves.Length) % 3];
        await using var course = await RelayCourse.OpenAsync(withChild: true, labelLength);
        var (bySlot, within) = course.Slots(RelayCourse.BySlot, 2);
        var (byLabel, _) = course.Slots(RelayCourse.ByLabel, 2);
        ExpectBorders();

        var writer = new RelayWriter(course, [.. bySlot.Concat(byLabel).Append(within).Distinct()], Courses[moves], Writes, seed);
        HashSet<(string, long)> borders = [.. bySlot.Select(slot => (RelayCourse.BySlot, slot)), .. byLabel.Select(slot => (RelayCourse.ByLabel, slot))];
        var readers = course.Nodes
            .SelectMany(node => Enumerable.Range(0, ReadersOfANode).Select(number => new RelayReader(course, node, writer, borders, (seed * 100) + number)))
            .ToList();

        await ReadersAndWriter.RunAsync(readers.Count, number => readers[number].Read, async () =>
        {
            await writer.WriteAsync();
            await course.FollowAsync();
        });

        foreach (var reader in readers)
        {
            output.WriteLine($"Seed {seed}, {moves}, labels of {labelLength}, {reader.Name}: {reader.Reads} reads beside {writer.Writes} writes; {reader.Raced} met a change of the owner, "
                + $"{reader.RacedAcross} from one side of a separator to the other; {reader.FoundBefore} found it before a separator, {reader.FoundAfter} after one, {reader.Absent} nobody; "
                + $"the node passed {reader.Longest} positions in the longest.");
        }

        await writer.LeaveAllAsync();
        await course.FollowAsync();

        // Relays that crowd a slot and leave again split and merge the leaves about it, and its separator can go with them.
        if (!Courses[moves].Contains(RelayMoveEnum.Crowd))
        {
            ExpectBorders();
        }

        void ExpectBorders()
        {
            foreach (var slot in bySlot)
            {
                course.ExpectBorder(RelayCourse.BySlot, slot);
            }

            foreach (var slot in byLabel)
            {
                course.ExpectBorder(RelayCourse.ByLabel, slot);
            }
        }
    }
}
