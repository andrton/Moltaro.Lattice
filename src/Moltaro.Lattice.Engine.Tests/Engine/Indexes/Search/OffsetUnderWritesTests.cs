using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A search whose Offset lies past its last match ends a few rounds after its walk is exhausted, however often
// another entity type is written, with no token and no ReadTimeLimit to end it (docs/design/ordered-index.md, "How
// a range is walked", 7). The test counts the roots the step takes (TakenRoots): a round that walks again over an
// entry it passed takes that root again.
public sealed class OffsetUnderWritesTests
{
    // The rounds after the walk is exhausted that may walk again over an entry it passed.
    private const int RoundsAfterTheEnd = 2;

    // The key of the matches of the search by a full key, and the leading field of those of the search by
    // leading fields.
    private const long Number = 7;

    private const string First = "m";

    // A search by a full key or by leading fields, with its matches once within one round and once over two.
    public static TheoryData<bool, int> Searches => new()
    {
        { true, EntityTable.EntriesPerRound / 2 },
        { true, (2 * EntityTable.EntriesPerRound) + 1 },
        { false, EntityTable.EntriesPerRound / 2 },
        { false, (2 * EntityTable.EntriesPerRound) + 1 },
    };

    [Theory(Skip = NotBuiltYet.Reason)]
    [MemberData(nameof(Searches))]
    public async Task Find_whose_Offset_lies_past_its_last_match_ends_while_another_entity_type_is_written_without_pause(bool fullKey, int matches)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8);
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var options = new LatticeFindOptions { Offset = matches + 1 };
        var search = fullKey
            ? await ByFullKeyAsync(database, matches, options)
            : await ByLeadingFieldsAsync(database, matches, options);

        await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = 1, Number = 0 });

        // The roots the walk takes when nothing is published.
        var quiet = TakenRoots.Arm(database, waitingTakes: 0);

        Assert.Equal((0, false), search());

        // The same search while another thread writes without pause, and every take waits for a publication, so
        // that every round that takes a root sees one. A round that ends for room or after EntriesPerRound entries
        // does not look at the sequence: only rounds after the walk is exhausted take roots beyond the quiet count.
        var walked = quiet.Taken;
        var underWrites = TakenRoots.Arm(database, waitingTakes: walked + RoundsAfterTheEnd);
        var stop = false;
        var writer = OwnThread.Run(() =>
        {
            for (var number = 1L; !Volatile.Read(ref stop) && !underWrites.PastWaits; number++)
            {
                OwnThread.Wait(uncounted.ReplaceAsync(new IndexSchema.Uncounted { Id = 1, Number = number }));
            }
        });

        var answer = await OwnThread.Run(search).WaitAsync(TestWait.Bound);

        Volatile.Write(ref stop, true);
        await writer.WaitAsync(TestWait.Bound);

        Assert.Equal((0, false), answer);
        Assert.True(underWrites.Taken - walked <= RoundsAfterTheEnd,
            $"Under the writes the step took {underWrites.Taken} roots, {walked} on a quiet database: after its walk was exhausted it walked again over what it had passed.");
    }

    // Matches of Counted at the key Number, between two entities of the keys beside it, and the search by the
    // full key of ByNumber, as the number of entities it returns and whether it has more.
    private static async Task<Func<(int, bool)>> ByFullKeyAsync(EngineDatabase database, int matches, LatticeFindOptions options)
    {
        var counted = database.Set<IndexSchema.Counted>();

        await counted.InsertAsync(new IndexSchema.Counted { Id = 0, Number = Number - 1 });

        for (var id = 1L; id <= matches; id++)
        {
            await counted.InsertAsync(new IndexSchema.Counted { Id = id, Number = Number });
        }

        await counted.InsertAsync(new IndexSchema.Counted { Id = matches + 1, Number = Number + 1 });

        var byNumber = counted.Index("ByNumber");

        return () =>
        {
            var found = byNumber.Find(IndexKey.Equal(Number), options);

            return (found.Items.Count, found.HasMore);
        };
    }

    // Matches of Tripled whose First is First, each with a Second of its own, between two entities whose First lies
    // beside it, and the search by the leading field of ByAll.
    private static async Task<Func<(int, bool)>> ByLeadingFieldsAsync(EngineDatabase database, int matches, LatticeFindOptions options)
    {
        var tripled = database.Set<IndexSchema.Tripled>();

        await tripled.InsertAsync(new IndexSchema.Tripled { Id = 0, First = "l", Second = "a", Third = "a" });

        for (var id = 1L; id <= matches; id++)
        {
            await tripled.InsertAsync(new IndexSchema.Tripled { Id = id, First = First, Second = $"{id:D4}", Third = "a" });
        }

        await tripled.InsertAsync(new IndexSchema.Tripled { Id = matches + 1, First = "n", Second = "a", Third = "a" });

        var byAll = tripled.Index("ByAll");

        return () =>
        {
            var found = byAll.Find(IndexKey.Equal(First), options);

            return (found.Items.Count, found.HasMore);
        };
    }
}
