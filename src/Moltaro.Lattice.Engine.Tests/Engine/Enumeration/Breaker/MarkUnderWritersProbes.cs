using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Storage.Hashing;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration.Breaker;

// A pass of a MemoryOnly master under writers that never pause (TaggedWriters), running before it begins: single
// inserts that free slots, batches of many members, colliding keys that fill a chain and its overflow buckets, the
// same keys deleted and inserted again, and the stable entities replaced throughout. The consumer forces a growth of
// the primary index at a step, and a publication lands between every two steps. A pass returns each stable entity
// once, no key twice, and no insert begun after its start, and its rounds stay within its steps, its room rounds and
// the words of the tables it walks (docs/design/arena-protocol.md, "An enumeration"). It stops one step past one for
// each stable entity and each insert noted before it began.
public sealed class MarkUnderWritersProbes
{
    // The Number of what the consumer inserts to grow the index, and its first key, apart from every key of the writers.
    private const long ConsumerNumber = -1;

    private const long FirstConsumerKey = 900_000_000;

    private const int MostConsumerInserts = 100_000;

    public static TheoryData<string, string> Cases
    {
        get
        {
            var cases = new TheoryData<string, string>();

            foreach (var kind in TaggedWriters.Kinds)
            {
                foreach (var growth in new[] { "before its first step", "halfway", "before its last step" })
                {
                    cases.Add(kind, growth);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_pass_under_writers_that_never_pause_returns_each_stable_entity_once_and_no_insert_begun_after_it_began_within_its_rounds(string writers, string growth)
    {
        var rounds = new ReadRounds();

        await using var database = await rounds.OpenAsync(IndexSchema.Utf8, TaggedWriters.Seed);
        var uncounted = database.Set<IndexSchema.Uncounted>();

        await TaggedWriters.FillAsync(uncounted);

        // The words of each table replaced by a growth, measured when the growth switch runs: the old table is never
        // written again once the grown one is published (PrimaryIndex.Grow). Growths run under the lock of the writes.
        var index = PrimaryIndexField.Of(database.Parts!.Tables.Stored((uint)uncounted.EntityType.Id));
        var table = index.TableAndVersion(out _);
        var walked = new List<long>();

        void Grew()
        {
            lock (walked)
            {
                walked.Add(WordsOf(table));
                table = index.TableAndVersion(out _);
            }

            database.ArmGrowthSwitch(uncounted.EntityType, Grew);
        }

        int Growths()
        {
            lock (walked)
            {
                return walked.Count;
            }
        }

        // The tables walked so far: those replaced, and the one in use, measured now.
        List<long> Walked()
        {
            lock (walked)
            {
                return [.. walked, WordsOf(table)];
            }
        }

        database.ArmGrowthSwitch(uncounted.EntityType, Grew);

        var stop = false;
        var running = TaggedWriters.Start(database, writers, () => Volatile.Read(ref stop));
        var growAt = growth switch
        {
            "before its first step" => 0,
            "halfway" => TaggedWriters.Stable / 2,
            _ => TaggedWriters.Stable - 1,
        };

        var taking = OwnThread.Run(() => rounds.Count(() =>
        {
            // The writers have published before the pass begins.
            PublicationOrEnd(database, running);

            using var pass = uncounted.Enumerate().GetEnumerator();

            // Noted after the pass took its mark: an insert noted later was prepared after it.
            var submitted = running.Submitted();
            var most = TaggedWriters.Stable + TaggedWriters.InsertsUpTo(submitted) + 1;
            var returned = new List<IndexSchema.Uncounted>();
            var consumer = FirstConsumerKey;
            var grown = false;

            while (returned.Count < most)
            {
                if (returned.Count == growAt && !grown)
                {
                    var before = Growths();

                    grown = true;

                    while (Growths() == before)
                    {
                        Assert.True(consumer < FirstConsumerKey + MostConsumerInserts, "The primary index did not grow.");
                        OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = consumer++, Number = ConsumerNumber }));
                    }
                }

                PublicationOrEnd(database, running);

                if (!pass.MoveNext())
                {
                    return (returned, submitted, most, Ended: true, Readings: rounds.Readings, Tables: Walked());
                }

                returned.Add(pass.Current);
            }

            return (returned, submitted, most, Ended: false, Readings: rounds.Readings, Tables: Walked());
        }));

        var failure = await Record.ExceptionAsync(() => taking.WaitAsync(Bound));

        Volatile.Write(ref stop, true);
        await running.Running.WaitAsync(Bound);
        Assert.Null(failure);

        var (entities, noted, cap, ended, readings, tables) = await taking;
        var ids = entities.Select(entity => entity.Id).ToList();
        var stable = TaggedWriters.StableKeys.ToHashSet();
        var late = entities.Where(entity => !stable.Contains(entity.Id) && BegunAfter(entity.Number, noted)).ToList();

        Assert.True(ended, $"The pass had not ended after {cap} steps, one for each stable entity and each insert noted before it began, and one more.");
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.True(stable.IsSubsetOf(ids), $"The pass missed {stable.Count(id => !ids.Contains(id))} stable entities.");
        Assert.True(late.Count == 0,
            $"The pass returned {late.Count} entities inserted after it began, the first {late.FirstOrDefault()?.Id} with Number {late.FirstOrDefault()?.Number}.");

        // As the brief counts them: a step takes a reading as it starts and as it ends, and a round one; a round ends
        // with an entity, with the pass, for room, or after WordsPerRound words of the table it walks, and a growth
        // starts a walk of the grown table. The tables measured at the end of the pass hold at least what it walked.
        var steps = ids.Count + 1;
        var rooms = RoomRoundsFor(ids.Count);
        var bound = steps + rooms + tables.Sum(words => (int)((words + rooms) / EntityTable.WordsPerRound));
        var taken = readings - (2 * steps);

        Assert.True(taken <= bound,
            $"The pass took {taken} rounds: at most {bound} expected, {steps} steps, {rooms} rounds that made room, and the rounds " +
            $"of {EntityTable.WordsPerRound} words of the {tables.Count} tables it walked, of {string.Join(", ", tables)} words.");
    }

    // Whether the insert of an entity of a writer or of the consumer began after the serials noted.
    private static bool BegunAfter(long number, long[] noted)
    {
        if (number == ConsumerNumber)
        {
            return true;
        }

        var (writer, serial) = TaggedWriters.TagOf(number);

        return serial > noted[writer];
    }

    // Waits until the database publishes once more, or the writers have stopped.
    private static void PublicationOrEnd(EngineDatabase database, TaggedWriters running)
    {
        var seen = database.Position;

        Assert.True(SpinWait.SpinUntil(() => !database.Position.Equals(seen) || running.Finished, Bound), "The writers did not publish.");
    }

    // The rounds that stop for room while a pass returns its keys: one before the first key, and one before each key
    // that would take more than three quarters of the places (ReturnedKeys.PlacesFor).
    private static int RoomRoundsFor(int keys)
    {
        var rooms = 0;
        var places = 0L;

        for (var count = 1; count <= keys; count++)
        {
            var next = ReturnedKeys.PlacesFor(count, places);

            if (next != places)
            {
                rooms++;
                places = next;
            }
        }

        return rooms;
    }

    // The words a walk of the table reads to its end: of its main buckets, then of the overflow buckets it gave out.
    private static long WordsOf(IndexTable table)
    {
        var position = 0L;

        while (table.TryFindNext(ref position, long.MaxValue, out _, out _))
        {
        }

        return position;
    }
}
