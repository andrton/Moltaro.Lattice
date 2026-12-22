using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views.Breaker;

// Views under writers that never pause (TaggedWriters), among them colliding keys that fill, empty and extend the chain
// the viewed colliding keys lie in, and beside a writer that grows the primary index again and again while the views
// run. A view looks its key up once and a miss is its answer (docs/design/arena-protocol.md, "What a read sees"): it
// finds every stable key, misses every absent key, and offers the read switch exactly once, with a default handle only
// for a miss. The views go on until the index has grown Growths times, or for MostRounds rounds.
public sealed class ViewUnderWritersProbes
{
    private const int Growths = 4;

    private const int MostRounds = 2_000;

    private const long FirstGrowerKey = 800_000_000;

    [Theory]
    [MemberData(nameof(TaggedWriters.Kinds), MemberType = typeof(TaggedWriters))]
    public async Task Views_under_writers_that_never_pause_find_every_stable_key_and_miss_an_absent_key_after_one_lookup(string writers)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8, TaggedWriters.Seed);
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var records = database.Set("Uncounted");

        await TaggedWriters.FillAsync(uncounted);

        var growths = 0;

        void Grew()
        {
            Interlocked.Increment(ref growths);
            database.ArmGrowthSwitch(uncounted.EntityType, Grew);
        }

        database.ArmGrowthSwitch(uncounted.EntityType, Grew);

        // Only the views read: every offer of the switch is one of theirs.
        var misses = 0;
        var hits = 0;

        void Offer(RootHandle handle)
        {
            if (handle.Equals(default(RootHandle)))
            {
                Interlocked.Increment(ref misses);
            }
            else
            {
                Interlocked.Increment(ref hits);
            }

            database.ArmReadSwitch(Offer);
        }

        database.ArmReadSwitch(Offer);

        var stop = false;
        var running = TaggedWriters.Start(database, writers, () => Volatile.Read(ref stop));
        var grower = OwnThread.Run(() => Grow(database, () => Volatile.Read(ref stop) || Volatile.Read(ref growths) >= Growths));
        var stable = TaggedWriters.StableKeys.ToArray();
        var absent = TaggedWriters.AbsentKeys.ToArray();

        var viewing = OwnThread.Run(() =>
        {
            var (found, missed, rounds) = (0, 0, 0);

            while (rounds < MostRounds && (rounds == 0 || Volatile.Read(ref growths) < Growths))
            {
                rounds++;

                foreach (var id in stable)
                {
                    if (records.TryView(id, static view => view["Id"].Get<long>(), out var seen) && seen == id)
                    {
                        found++;
                    }
                }

                foreach (var id in absent)
                {
                    if (!records.TryView(id, static view => view["Id"].Get<long>(), out _))
                    {
                        missed++;
                    }
                }
            }

            return (found, missed, rounds);
        });

        var failure = await Record.ExceptionAsync(() => viewing.WaitAsync(Bound));

        Volatile.Write(ref stop, true);
        await running.Running.WaitAsync(Bound);
        await grower.WaitAsync(Bound);
        Assert.Null(failure);

        var (foundCount, missedCount, roundCount) = await viewing;

        Assert.True(Volatile.Read(ref growths) >= 1, "The index did not grow while the views ran.");
        Assert.Equal(roundCount * stable.Length, foundCount);
        Assert.Equal(roundCount * absent.Length, missedCount);
        Assert.Equal(roundCount * stable.Length, Volatile.Read(ref hits));
        Assert.True(Volatile.Read(ref misses) == roundCount * absent.Length,
            $"The views offered the switch with a default handle {misses} times, once for each of the {roundCount * absent.Length} views of an absent key expected.");
    }

    // Inserts batches of new keys until it is told to stop.
    private static void Grow(EngineDatabase database, Func<bool> stopped)
    {
        for (var id = FirstGrowerKey; !stopped();)
        {
            using var batch = database.CreateWriteBatch();

            for (var member = 0; member < 64; member++)
            {
                batch.Insert(new IndexSchema.Uncounted { Id = id++, Number = 0 });
            }

            OwnThread.Wait(batch.CommitAsync());
        }
    }
}
