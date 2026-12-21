using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A search whose Offset lies past its last match ends a few rounds after its walk is exhausted, whatever another
// entity type publishes meanwhile, with no token and no ReadTimeLimit to end it (docs/design/ordered-index.md,
// "How a range is walked", 7). The test counts the rounds of the step (SearchRounds) and makes a publication land
// inside every round that takes a root (PublicationAtEachTake).
public sealed class OffsetUnderWritesTests
{
    // The rounds a step may walk after the round that exhausts its walk.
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
        var rounds = new SearchRounds();

        await using var database = await OpenAsync(rounds);
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var options = new LatticeFindOptions { Offset = matches + 1 };
        var search = fullKey
            ? await ByFullKeyAsync(database, matches, options)
            : await ByLeadingFieldsAsync(database, matches, options);

        await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = 1, Number = 0 });

        // On a quiet database the round that exhausts the walk is the last one.
        Assert.Equal((0, false), rounds.Count(search));

        var quiet = rounds.Readings;

        // The same search while another thread writes without pause, and every take waits for a publication, so
        // that every round that takes a root meets one: the round that exhausts the walk, and a round that walks
        // again over what it passed. Both searches take one step, and the rounds before the walk is exhausted do
        // not depend on publications, so the step's readings beyond the quiet ones are its rounds after it.
        // Past the bound the takes stop waiting and the writer stops, so that a step that would not end does.
        var pastTheBound = () => rounds.Readings - quiet > RoundsAfterTheEnd;
        var stop = false;

        PublicationAtEachTake.Arm(database, waits: () => !pastTheBound());

        var writer = OwnThread.Run(() =>
        {
            for (var number = 1L; !Volatile.Read(ref stop) && !pastTheBound(); number++)
            {
                OwnThread.Wait(uncounted.ReplaceAsync(new IndexSchema.Uncounted { Id = 1, Number = number }));
            }
        });

        var answer = await OwnThread.Run(() => rounds.Count(search)).WaitAsync(TestWait.Bound);

        Volatile.Write(ref stop, true);
        await writer.WaitAsync(TestWait.Bound);

        Assert.Equal((0, false), answer);
        Assert.True(rounds.Readings - quiet <= RoundsAfterTheEnd,
            $"Under the writes the step walked {rounds.Readings - quiet} rounds after the round that exhausted its walk, at most {RoundsAfterTheEnd} expected.");
    }

    // A master whose reads take their timestamps from the rounds counted, under a time limit they never reach.
    private static async Task<EngineDatabase> OpenAsync(SearchRounds rounds)
    {
        var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = IndexSchema.Utf8,
                ReadTimeLimit = TimeSpan.FromDays(1),
            },
            new EngineTestInputs { ReadTimestamps = rounds.Timestamps });

        await database.OpenAsync();

        return database;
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
