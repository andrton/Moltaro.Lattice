using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers;

// Counts over members on a master and on its child, while one writer moves the members of half the shelves. A count is no
// snapshot: it lies between the shelves that kept a matching member all the time it ran and those that had one at some time.
public sealed class CountUnderWritersTests(ITestOutputHelper output)
{
    private const int Readers = 4;

    private const int Writes = 2_000;

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_beside_a_writer_lies_between_what_was_there_the_whole_time_and_what_was_there_at_some_time()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var moving = new MovingShelves(master);
        await moving.InsertAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        var (counts, moved) = (new int[Readers], new int[Readers]);

        // Every second reader reads the child.
        await ReadersAndWriter.RunAsync(
            Readers,
            reader =>
            {
                var read = reader;
                return () => Count(reader, read++);
            },
            () => OwnThread.Run(() => moving.Write(Writes)));

        output.WriteLine($"{Writes} writes; {string.Join(" + ", counts)} counts, and shelves moved during {string.Join(" + ", moved)}.");
        Assert.True(moved.Sum() > 0, "No shelf moved during a count.");

        void Count(int reader, int number)
        {
            var node = reader % 2 == 1 ? child : master;
            var search = MemberSearch.All[number % MemberSearch.All.Count];
            var shelves = node.Set<Shelf<long, long?>>();
            LatticeIndexCondition<Shelf<long, long?>>[] conditions = search.Condition is { } condition ? [shelves.Index(condition.Index).Condition(condition.Key)] : [];

            var before = Versions();
            var counted = shelves.Index(search.Index).Count(search.Key, conditions);
            var after = Versions();
            var (least, most) = (0, 0);

            for (var id = 1; id <= MovingShelves.OtherHolder; id++)
            {
                List<Shelf<long, long?>> states = [.. Enumerable.Range(before[id], after[id] - before[id] + 1).Select(version => MovingShelves.StateOf(id, version))];

                least += states.TrueForAll(search.IsAnswer) && states.Select(search.MatchesOf).Aggregate((kept, next) => [.. kept.Intersect(next)]).Count > 0 ? 1 : 0;
                most += states.Exists(search.IsAnswer) ? 1 : 0;
            }

            counts[reader]++;
            moved[reader] += before.SequenceEqual(after) ? 0 : 1;
            Assert.True(counted >= least && counted <= most,
                $"Reader {reader} on the {(node == child ? "child" : "master")}, {search}: counted {counted}, where {least} matched all the time and {most} at some time.");

            // The version of each shelf on the node, by its id.
            int[] Versions() => [0, .. Enumerable.Range(1, (int)MovingShelves.OtherHolder).Select(id => shelves.Get((long)id)!.Row)];
        }
    }
}
