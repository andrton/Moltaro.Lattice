using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Breaker;

// Find with options over matches of which every second one stays while the others and the entities beside the range are
// deleted, created again and moved, in waves that empty and fill the leaves between them, and another entity type is
// written: a publication lands at each root the search takes, for a bounded number of takes, and the writers never pause.
// Every match present throughout is met, counted once and never missed, and the search ends
// (docs/design/ordered-index.md, "How a range is walked", 7).
public sealed class ChurnedNeighboursProbes
{
    // Matches present throughout: with the others more than two rounds of a step, over many leaves.
    private const int Stable = 300;

    // The takes that wait for a publication: enough for every match, present throughout or not, to be met by one.
    private const int WaitingTakes = 2 * Stable;

    private const long Number = 7;

    private const string First = "m";

    public static TheoryData<bool, bool, int> Searches
    {
        get
        {
            var searches = new TheoryData<bool, bool, int>();
            foreach (var fullKey in new[] { true, false })
            {
                foreach (var reverse in new[] { true, false })
                {
                    foreach (var offset in new[] { 0, Stable / 2, Stable - 1 })
                    {
                        searches.Add(fullKey, reverse, offset);
                    }
                }
            }

            return searches;
        }
    }

    [Theory]
    [MemberData(nameof(Searches))]
    public async Task A_search_meets_every_match_present_throughout_while_the_leaves_around_it_are_emptied_and_filled(bool fullKey, bool reverse, int offset)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8);
        await FillAsync(database, fullKey);
        var stop = false;
        var takes = 0;
        PublicationAtEachTake.Arm(database, waits: () => ++takes <= WaitingTakes);
        var churn = OwnThread.Run(() => Churn(database, fullKey, () => Volatile.Read(ref stop)));

        var options = new LatticeFindOptions { Offset = offset, Reverse = reverse };
        var search = OwnThread.Run(() => fullKey
            ? database.Set<IndexSchema.Counted>().Index("ByNumber").Find(IndexKey.Equal(Number), options).Items.Select(row => row.Id).ToList()
            : database.Set<IndexSchema.Tripled>().Index("ByAll").Find(IndexKey.Equal(First), options).Items.Select(row => row.Id).ToList());
        var failure = await Record.ExceptionAsync(() => search.WaitAsync(TestWait.Bound));
        Volatile.Write(ref stop, true);
        await churn.WaitAsync(TestWait.Bound);
        Assert.Null(failure);

        var ids = await search;
        Assert.Equal(ids.Count, ids.Distinct().Count());

        // The matches present throughout have even keys. Those the Offset passed over are the first of them.
        var stable = ids.Where(id => id % 2 == 0).ToList();
        var expected = Enumerable.Range(1, Stable).Select(place => 2L * place);
        var inOrder = (reverse ? expected.Reverse() : expected).ToList();
        Assert.InRange(stable.Count, Stable - offset, Stable);
        Assert.Equal(inOrder[^stable.Count..], stable);
    }

    // Matches of the keys 2 to 2 * Stable + 1, whose odd ones come and go, with as many entities beside the range.
    private static async Task FillAsync(EngineDatabase database, bool fullKey)
    {
        for (var id = 2L; id <= (2 * Stable) + 1; id++)
        {
            await (fullKey
                ? database.Set<IndexSchema.Counted>().InsertAsync(new IndexSchema.Counted { Id = id, Number = Number })
                : database.Set<IndexSchema.Tripled>().InsertAsync(Match(id)));
        }

        await database.Set<IndexSchema.Uncounted>().InsertAsync(new IndexSchema.Uncounted { Id = 1, Number = 0 });
    }

    // Waves over the odd keys: each is deleted, created again as a match, moved below or above the range, and moved back.
    private static void Churn(EngineDatabase database, bool fullKey, Func<bool> stopped)
    {
        var counted = database.Set<IndexSchema.Counted>();
        var tripled = database.Set<IndexSchema.Tripled>();
        var uncounted = database.Set<IndexSchema.Uncounted>();
        for (var wave = 0; ; wave++)
        {
            for (var id = 3L; id <= (2 * Stable) + 1; id += 2)
            {
                if (stopped())
                {
                    return;
                }

                var beside = id % 4 == 1 ? 1 : -1;
                OwnThread.Wait((wave % 4, fullKey) switch
                {
                    (0, true) => counted.DeleteAsync(id),
                    (0, false) => tripled.DeleteAsync(id),
                    (1, true) => counted.InsertAsync(new IndexSchema.Counted { Id = id, Number = Number }),
                    (1, false) => tripled.InsertAsync(Match(id)),
                    (2, true) => counted.ReplaceAsync(new IndexSchema.Counted { Id = id, Number = Number + beside }),
                    (2, false) => tripled.ReplaceAsync(Match(id, beside > 0 ? "n" : "l")),
                    (_, true) => counted.ReplaceAsync(new IndexSchema.Counted { Id = id, Number = Number }),
                    (_, false) => tripled.ReplaceAsync(Match(id)),
                });
                if (id % 8 == 1)
                {
                    OwnThread.Wait(uncounted.ReplaceAsync(new IndexSchema.Uncounted { Id = 1, Number = id }));
                }
            }
        }
    }

    private static IndexSchema.Tripled Match(long id, string first = First) => new() { Id = id, First = first, Second = $"{id:D5}", Third = "a" };
}
