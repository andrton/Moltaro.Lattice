using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.TaggedWriters;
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

        var walked = WalkedTables.From(database, uncounted.EntityType);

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
            NextPosition.OrEnd(database, running.Running);

            using var pass = uncounted.Enumerate().GetEnumerator();

            // Noted after the pass took its mark: an insert noted later was prepared after it.
            var submitted = running.Submitted();
            var most = TaggedWriters.MostSteps(submitted);
            var returned = new List<IndexSchema.Uncounted>();
            var consumer = FirstConsumerKey;
            var grown = false;

            while (returned.Count < most)
            {
                if (returned.Count == growAt && !grown)
                {
                    var before = walked.Growths;

                    grown = true;

                    while (walked.Growths == before)
                    {
                        Assert.True(consumer < FirstConsumerKey + MostConsumerInserts, "The primary index did not grow.");
                        OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = consumer++, Number = ConsumerNumber }));
                    }
                }

                NextPosition.OrEnd(database, running.Running);

                if (!pass.MoveNext())
                {
                    return (returned, submitted, most, Ended: true, Readings: rounds.Readings, Tables: walked.Words());
                }

                returned.Add(pass.Current);
            }

            return (returned, submitted, most, Ended: false, Readings: rounds.Readings, Tables: walked.Words());
        }));

        var failure = await Record.ExceptionAsync(() => taking.WaitAsync(Bound));

        Volatile.Write(ref stop, true);
        await running.Running.WaitAsync(Bound);
        Assert.Null(failure);

        var (entities, noted, cap, ended, readings, tables) = await taking;

        TaggedWriters.AssertPass(entities, noted, cap, ended);

        // The tables measured at the end of the pass hold at least what it walked.
        PassRoundBound.AssertHolds(readings, entities.Count, tables);
    }
}
