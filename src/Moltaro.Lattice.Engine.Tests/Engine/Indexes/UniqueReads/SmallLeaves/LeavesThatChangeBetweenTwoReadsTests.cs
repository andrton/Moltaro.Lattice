using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves.LeafSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// What the tree does to the two leaves of a walk while a read stands between them, or at the end of its look, and how many
// looks the read then takes (docs/design/ordered-index.md, "The read by the full key of a unique index"). The switch is
// offered at every crossing to another leaf, at each root, at the end of a look and before the first leaf is read again.
public sealed class LeavesThatChangeBetweenTwoReadsTests
{
    // Berths 1 to 16 fill four leaves, and the first of the third leaf goes: its entry stays as a separator.
    private const long Separator = 9;

    private static readonly string[] Forms = ["Get", "TryView by name"];

    private static readonly Dictionary<string, Course> Courses = new()
    {
        ["the second leaf empties"] = new(16, Separator, [], [batch => Delete(batch, 10, 11, 12)], Offers: 3),
        ["the tree loses a level"] = new(24, 13, [], [batch => Delete(batch, [.. Enumerable.Range(14, 11).Select(id => (long)id)])], Offers: 3, Height: (3, 2)),
        ["the tree gains a level"] = new(20, Separator, [], [batch => batch.Insert(Standing(21))], Offers: 3, Height: (2, 3)),
        ["the first leaf splits"] = new(16, Separator, [], [batch => batch.Insert(Of(30, NumberOf(8) + 5))], Offers: 5),
        ["the first leaf is written and written back"] = new(16, Separator, [],
            [batch => batch.Replace(Of(8, NumberOf(8) + 5)), batch => batch.Replace(Standing(8))], Offers: 5),

        // Nothing is written into the first leaf, and yet the read looks again: another leaf has merged with it.
        ["the leaf before merges with the first"] = new(16, Separator, [3, 4, 7, 8], [batch => Delete(batch, 2)], Offers: 5),
        ["the second leaf merges with the first"] = new(16, Separator, [7, 8, 12], [batch => Delete(batch, 10)], Offers: 4),
    };

    public static TheoryData<string, string, string, int> Changes =>
        new MatrixTheoryData<string, string, string, int>(LeafNodes.Names, Forms, [.. Courses.Keys], [1, 2]);

    public static TheoryData<string, string> Reads => new MatrixTheoryData<string, string>(LeafNodes.Names, Forms);

    // The change comes at the first offer, between the two leaves, or at the second, the end of the look.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Number_nobody_has_is_absent_after_the_looks_its_leaves_ask_for(string node, string form, string change, int at)
    {
        var course = Courses[change];
        var (heightBefore, heightAfter) = course.Height ?? (2, 2);
        await using var nodes = await LeafNodes.OpenAsync(node);
        await FillAsync(nodes, course.Berths);
        var tree = await nodes.WriteAsync(batch => Delete(batch, [course.Free, .. course.Gone]));
        Assert.Contains(NumberOf(course.Free), tree.Separators);
        Assert.Equal(heightBefore, tree.Height);

        var (answer, offers) = await ReadAsync(nodes, form, NumberOf(course.Free), offer =>
        {
            foreach (var write in offer == at ? course.Writes : [])
            {
                tree = nodes.WriteMeanwhile(write);
            }
        });

        Assert.Equal(heightAfter, tree.Height);
        Assert.Equal((default, course.Offers), (answer, offers));
    }

    // The number goes and comes to an entity whose entry lies after the separator the walk goes on from. The first leaf, full and
    // now the last, gets a leaf beside it, so the walk goes through the first leaf twice before it reaches that one.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Walk_that_a_new_separator_sends_through_the_first_leaf_again_finds_the_owner(string node, string form)
    {
        await using var nodes = await LeafNodes.OpenAsync(node);
        await FillAsync(nodes, 9);

        var (answer, offers) = await ReadAsync(nodes, form, NumberOf(9), offer =>
        {
            if (offer == 1)
            {
                nodes.WriteMeanwhile(batch => Delete(batch, 9));
                var tree = nodes.WriteMeanwhile(batch => batch.Insert(Of(30, NumberOf(9))));
                Assert.Equal([NumberOf(9)], tree.Leaves[2]);
            }
        });

        Assert.Equal((30, 3), (answer.Id, offers));
    }

    // The same, and the new owner has gone before the walk goes on: over more than two leaves nothing is said of the value, and the
    // next look says it.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Number_is_absent_only_after_another_look_when_a_new_separator_made_the_walk_longer(string node, string form)
    {
        await using var nodes = await LeafNodes.OpenAsync(node);
        await FillAsync(nodes, 9);

        var (answer, offers) = await ReadAsync(nodes, form, NumberOf(9), offer =>
        {
            if (offer == 1)
            {
                nodes.WriteMeanwhile(batch => Delete(batch, 9));
                nodes.WriteMeanwhile(batch => batch.Insert(Of(30, NumberOf(9))));
                nodes.WriteMeanwhile(batch => batch.Insert(Standing(10)));
                var tree = nodes.WriteMeanwhile(batch => Delete(batch, 30));
                Assert.Equal([NumberOf(10)], tree.Leaves[2]);
                Assert.Contains(NumberOf(9), tree.Separators);
            }
        });

        Assert.Equal((default, 5), (answer, offers));
    }

    // The number goes, and comes to an entity whose entry lies before the separator the walk goes on from. The entry is then
    // in a leaf the walk reaches behind it, and the first leaf is the same node: the read says absent, as was so between the two
    // batches. In one batch the number is never free, the entry goes into the first leaf, and the read finds the owner.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Owner_whose_entry_the_walk_goes_past_is_missed_only_when_the_number_was_free_meanwhile(string node, string form)
    {
        foreach (var inOneBatch in new[] { false, true })
        {
            await using var nodes = await LeafNodes.OpenAsync(node);
            await FillAsync(nodes, 9);

            var (answer, offers) = await ReadAsync(nodes, form, NumberOf(9), offer =>
            {
                if (offer != 1)
                {
                    return;
                }

                if (inOneBatch)
                {
                    nodes.WriteMeanwhile(batch =>
                    {
                        batch.Delete<Berth, long>(9);
                        batch.Replace(Of(1, NumberOf(9)));
                    });
                }
                else
                {
                    nodes.WriteMeanwhile(batch => Delete(batch, 9));
                    var tree = nodes.WriteMeanwhile(batch => batch.Replace(Of(1, NumberOf(9))));
                    Assert.Equal([NumberOf(9)], tree.Leaves[2]);
                }
            });

            Assert.Equal(inOneBatch ? (1, 4) : (0, 3), (answer.Id, offers));
            Assert.Equal(1, BerthRead.Of(nodes.Reader, form, NumberOf(9)).Id);
        }
    }

    private static long NumberOf(long id) => 1_000 + (10 * id);

    private static Berth Standing(long id) => Of(id, NumberOf(id));

    private static void Delete(ILatticeWriteBatch batch, params long[] ids)
    {
        foreach (var id in ids)
        {
            batch.Delete<Berth, long>(id);
        }
    }

    // Berths from 1 on, each with a number after the one before, in full leaves whose separators are their first entries.
    private static async Task FillAsync(LeafNodes nodes, int berths)
    {
        var tree = await nodes.WriteAsync(batch =>
        {
            for (var id = 1; id <= berths; id++)
            {
                batch.Insert(Standing(id));
            }
        });
        Assert.Equal(Enumerable.Range(1, berths).Select(id => NumberOf(id)).Chunk(WideEntriesOfALeaf).Select(leaf => leaf.ToList()).ToList(), tree.Leaves);
    }

    private static async Task<(SlotOwner Answer, int Offers)> ReadAsync(LeafNodes nodes, string form, long number, Action<int> atOffer)
    {
        var offers = 0;
        nodes.Reader.ArmReadSwitch(Offered);
        var answer = await OwnThread.Run(() => BerthRead.Of(nodes.Reader, form, number)).WaitAsync(Bound);
        nodes.Reader.ArmReadSwitch(static _ => { });

        return (answer, offers);

        void Offered(RootHandle root)
        {
            Assert.True(++offers <= 20, "The read goes on though nothing is written any more.");
            atOffer(offers);
            nodes.Reader.ArmReadSwitch(Offered);
        }
    }

    // The berths there are, the one whose number is read and which goes, those that go with it, what is written while the read
    // stands, the offers of the switch the read then makes, and the height of the tree before and after, 2 where it stays.
    private sealed record Course(int Berths, long Free, long[] Gone, Action<ILatticeWriteBatch>[] Writes, int Offers, (int Before, int After)? Height = null);
}
