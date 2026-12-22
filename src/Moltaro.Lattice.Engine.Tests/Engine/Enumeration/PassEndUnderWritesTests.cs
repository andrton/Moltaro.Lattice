using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration;

// A pass ends at the round that walks to the end of its table, whatever the database published during it
// (docs/design/arena-protocol.md, "An enumeration"), so a writer that never pauses (UnpausedWriter) cannot hold it
// back, and it still returns every entity present throughout once and no key twice; a replace changes no entry of
// the index. The test counts the rounds of the pass (ReadRounds) against those of the same pass on a quiet database,
// and makes a publication land in the round that reached the end of the table, where the pass offers the switch of
// the engine with a default handle (PublicationAtEachTake). Its tables follow from the layout of the primary index
// (Storage.Hashing.IndexTable): one that a round walks whole, one that a step crosses in several rounds, and one that
// grows during the pass.
public sealed class PassEndUnderWritesTests
{
    // The seed of the primary indexes, so that a second database opened with it places every entry where the first does.
    private const ulong Seed = 0x9E3779B97F4A7C15;

    // 63 entities and the key of the writer, 64 entries, lie in 16 main buckets, since the main table doubles only once
    // it holds MostEntriesPerBucket a bucket, and in at most 9 overflow buckets, one for every EntriesPerBucket entries a
    // chain holds beyond its main bucket: 175 words of 7 a bucket, which one round walks whole.
    private const int InOneRound = 63;

    // 600 entities lie in 256 main buckets, 1,792 words. Then the 257 that a first pass returns one after another, after
    // its first 100, are deleted: an entry does not move within a table and a walk takes its words in their order, so
    // more words than a round walks lie between the entities on either side of them, and the step that passes them
    // walks several rounds. 343 entities remain.
    private const int InSeveralRounds = 600;

    private const int BeforeTheDeleted = 100;

    private const int Deleted = EntityTable.WordsPerRound + 1;

    // 512 entities fill 128 main buckets, so that the next insert doubles them. It comes once the pass has returned half
    // of them: the first insert of the writer of the entity type of the pass, or else that of the test, which deletes
    // the entity again.
    private const int FillingTheTable = 512;

    private const int GrowthAt = FillingTheTable / 2;

    // The rounds a writer of the entity type of the pass may add: its key, when the pass meets it, splits a round, and
    // an overflow bucket its insert takes moves the end of the table, perhaps past the bound of a round. The pass makes
    // no room for its key: 64, 344 and 513 keys need no more places than one key fewer (ReturnedKeys.PlacesFor).
    private const int RoundsOfAWriterOfItsEntityType = 2;

    // Whether the writer writes the entity type of the pass, and the table.
    public static TheoryData<bool, string> Passes => new()
    {
        { false, "one round" },
        { false, "several rounds" },
        { false, "a growth" },
        { true, "one round" },
        { true, "several rounds" },
        { true, "a growth" },
    };

    [Theory(Skip = WithoutAQuietRound.Pending)]
    [MemberData(nameof(Passes))]
    public async Task Pass_under_a_writer_that_never_pauses_ends_within_the_rounds_of_the_same_pass_on_a_quiet_database_and_returns_every_entity_present_throughout_once(bool itsEntityType, string table)
    {
        var growth = table == "a growth";
        var rounds = new ReadRounds();

        await using var database = await rounds.OpenAsync(IndexSchema.Utf8, Seed);
        var present = await FillAsync(database, table);

        // The quiet pass: of this database, or, with a growth, of a second one opened and filled the same way, with
        // the same growth at the same step.
        int quiet;

        await using (var twin = growth ? await rounds.OpenAsync(IndexSchema.Utf8, Seed) : null)
        {
            var quietDatabase = twin ?? database;

            if (twin is not null)
            {
                Assert.Equal(present, await FillAsync(twin, table));
            }

            var quietReturned = new List<long>();

            rounds.Count(() => Take(quietDatabase, quietReturned, step =>
            {
                if (growth && step == GrowthAt)
                {
                    GrowAndDelete(quietDatabase);
                }
            }));

            quiet = RoundsOf(rounds, quietReturned);
            Assert.Equal(present, quietReturned.Order());
        }

        // The same pass under the writer, which starts before the first step, or at the step of the growth, with a
        // publication in the round that reached the end of the table. Past the bound the switch stops waiting and the
        // writer stops, so that a pass that would not end does.
        var bound = itsEntityType ? RoundsOfAWriterOfItsEntityType : 0;
        var returned = new List<long>();
        var past = false;
        var stop = false;
        Task? writer = null;

        PublicationAtEachTake.Arm(database, waits: () =>
        {
            if (RoundsInsideAStep(rounds, returned) - quiet > bound)
            {
                Volatile.Write(ref past, true);
            }

            return !Volatile.Read(ref past);
        });

        void StartWriter() =>
            Volatile.Write(ref writer, UnpausedWriter.Start(database, itsEntityType, present, () => Volatile.Read(ref stop) || Volatile.Read(ref past)));

        var pass = OwnThread.Run(() => rounds.Count(() => Take(database, returned, step =>
        {
            if (step != (growth ? GrowthAt : 0))
            {
                return;
            }

            if (!growth)
            {
                StartWriter();
            }
            else if (itsEntityType)
            {
                var grown = ArmGrowth(database);

                StartWriter();
                Assert.True(grown.Wait(Bound), "The first insert of the writer did not grow the primary index.");
            }
            else
            {
                StartWriter();
                GrowAndDelete(database);
            }
        })));

        var failure = await Record.ExceptionAsync(() => pass.WaitAsync(Bound));

        Volatile.Write(ref stop, true);

        if (Volatile.Read(ref writer) is { } running)
        {
            await running.WaitAsync(Bound);
        }

        Assert.Null(failure);

        var written = RoundsOf(rounds, returned);

        Assert.Equal(returned.Count, returned.Distinct().Count());
        Assert.Equal(present, returned.Where(id => id != UnpausedWriter.OwnKey).Order());
        Assert.True(written - quiet <= bound,
            $"Under the writer the pass took {written} rounds, the same pass on a quiet database {quiet}: at most {bound} more expected.");
    }

    // Fills Uncounted for the table, and the keys of the entities present, in their order.
    private static async Task<List<long>> FillAsync(EngineDatabase database, string table)
    {
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var count = table switch
        {
            "one round" => InOneRound,
            "several rounds" => InSeveralRounds,
            _ => FillingTheTable,
        };

        for (var id = 1L; id <= count; id++)
        {
            await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 });
        }

        var deleted = table == "several rounds"
            ? uncounted.Enumerate().Skip(BeforeTheDeleted).Take(Deleted).Select(entity => entity.Id).ToHashSet()
            : [];

        foreach (var id in deleted)
        {
            await uncounted.DeleteAsync(id);
        }

        return [.. Enumerable.Range(1, count).Select(id => (long)id).Where(id => !deleted.Contains(id))];
    }

    // Takes a pass of Uncounted to its end on this thread, adds the key of each entity it returns, and calls
    // beforeStep with the count of entities returned before each step.
    private static int Take(EngineDatabase database, List<long> returned, Action<int> beforeStep)
    {
        using var pass = database.Set<IndexSchema.Uncounted>().Enumerate().GetEnumerator();

        while (true)
        {
            beforeStep(returned.Count);

            if (!pass.MoveNext())
            {
                return returned.Count;
            }

            returned.Add(pass.Current.Id);
        }
    }

    // The rounds of a pass that has ended: a step takes a reading as it starts, one in each round and one as it ends
    // (ReadRounds), and the pass took a step for each entity it returned and one that found none.
    private static int RoundsOf(ReadRounds rounds, List<long> returned) =>
        rounds.Readings - (2 * (returned.Count + 1));

    // On the thread of the pass, inside a step: the rounds so far, this one included. The step has taken its first
    // reading and not its last.
    private static int RoundsInsideAStep(ReadRounds rounds, List<long> returned) =>
        rounds.Readings - (2 * returned.Count) - 1;

    // The insert that doubles the main table, of the key of the writer, then its delete.
    private static void GrowAndDelete(EngineDatabase database)
    {
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var grown = ArmGrowth(database);

        OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = UnpausedWriter.OwnKey, Number = 0 }));
        Assert.True(grown.IsCompleted, "The insert did not grow the primary index.");
        OwnThread.Wait(uncounted.DeleteAsync(UnpausedWriter.OwnKey));
    }

    // Completes at the next growth of the primary index of Uncounted (EngineDatabase.ArmGrowthSwitch).
    private static Task ArmGrowth(EngineDatabase database)
    {
        var grown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        database.ArmGrowthSwitch(database.Set<IndexSchema.Uncounted>().EntityType, () => grown.TrySetResult());

        return grown.Task;
    }
}
