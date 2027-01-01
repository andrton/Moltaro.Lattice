using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers;

// Searches over members in every form, on a master and on its child, while one writer moves the members of half the shelves
// and a token between two of them. Every shelf that keeps a matching member comes every time, none comes twice, and each as
// some write left it, in a state that matches, no older than what had completed on the master before the step began.
// LATTICE_MEMBER_WRITES gives the writes of a long run.
public sealed class MembersUnderWritersTests(ITestOutputHelper output)
{
    private const int Readers = 6;

    private static readonly int Writes = LongRun.Number("LATTICE_MEMBER_WRITES", 3_000);

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Searches_beside_a_writer_of_members_return_every_entity_that_keeps_a_match_none_twice_and_nothing_stale()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var moving = new MovingShelves(master);
        await moving.InsertAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        var moved = new long[Readers];

        // Every third reader reads the child.
        await ReadersAndWriter.RunAsync(
            Readers,
            reader =>
            {
                var read = reader;
                return () => moved[reader] += Read(reader, read++);
            },
            () => OwnThread.Run(() => moving.Write(Writes)));

        output.WriteLine($"{Writes} writes; {string.Join(" + ", moved)} shelves that move came.");
        Assert.True(moved.Sum() > 0, "No shelf that moves came.");

        // How many shelves that move the search returned.
        int Read(int reader, int number)
        {
            var node = reader % 3 == 2 ? child : master;
            var search = MemberSearch.All[number % MemberSearch.All.Count];
            var form = number / MemberSearch.All.Count % 3;
            var what = $"Reader {reader} on the {(node == child ? "child" : "master")} at {node.Position}, {search}, form {form}";
            var returned = new HashSet<long>();
            var index = node.Set<Shelf<long, long?>>().Index(search.Index);
            LatticeIndexCondition<Shelf<long, long?>>[] conditions = search.Condition is { } condition ? [node.Set<Shelf<long, long?>>().Index(condition.Index).Condition(condition.Key)] : [];
            var place = form == 2 ? long.MaxValue : long.MinValue;

            if (form == 0)
            {
                using var steps = index.Find(search.Key, conditions).GetEnumerator();

                while (true)
                {
                    var completed = Completed();

                    if (!steps.MoveNext())
                    {
                        break;
                    }

                    Take(steps.Current, completed);
                }
            }
            else
            {
                var completed = Completed();

                foreach (var shelf in index.Find(search.Key, new LatticeFindOptions { Reverse = form == 2 }, conditions).Items)
                {
                    Take(shelf, completed);
                }
            }

            var missed = Enumerable.Range(1, (int)MovingShelves.OtherHolder).Where(id => search.IsPromised(id) && !returned.Contains(id)).ToList();
            Assert.True(missed.Count == 0, $"{what}: {string.Join(", ", missed)} keep a matching member and did not come; {returned.Count} came.");

            return returned.Count(MovingShelves.Moves);

            // What had completed on the master; a child may lag behind it.
            long[] Completed() => node == child ? new long[MovingShelves.OtherHolder + 1] : [.. Enumerable.Range(0, (int)MovingShelves.OtherHolder + 1).Select(id => moving.Done(id))];

            void Take(Shelf<long, long?> shelf, long[] completed)
            {
                var state = MovingShelves.StateOf(shelf.Id, shelf.Row);

                Assert.True(returned.Add(shelf.Id), $"{what}: {shelf.Id} came twice, the second time in its version {shelf.Row}.");
                Assert.True(shelf.Row >= completed[shelf.Id], $"{what}: {shelf.Id} came in its version {shelf.Row}, and {completed[shelf.Id]} had completed before.");
                Assert.True(shelf.Row <= moving.Begun(shelf.Id), $"{what}: {shelf.Id} came in a version {shelf.Row} that no write has begun.");
                Assert.True(
                    (state.Elements ?? []).SequenceEqual(shelf.Elements ?? []) && state.Members.SetEquals(shelf.Members) && state.Lines.Select(line => line!.Value).SequenceEqual(shelf.Lines.Select(line => line!.Value)),
                    $"{what}: {shelf.Id} came with members that its version {shelf.Row} does not have.");
                Assert.True(search.IsAnswer(shelf), $"{what}: {shelf.Id} came in its version {shelf.Row}, which does not match.");

                // It stands at one of its matching members, at the place of the one before it or further on.
                var further = search.MatchesOf(shelf).Where(member => form == 2 ? member <= place : member >= place).ToList();
                Assert.True(further.Count > 0, $"{what}: {shelf.Id} came after the member {place} and has no matching one from there on.");
                place = form == 2 ? further[^1] : further[0];
            }
        }
    }
}
