using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views.Breaker;

// Views under writers that never pause (TaggedWriters), among them colliding keys that fill, empty and extend the chain
// the viewed colliding keys lie in, and beside a writer that grows the primary index again and again while the views
// run. A view looks its key up once and a miss is its answer (docs/design/arena-protocol.md, "What a read sees"): it
// finds every stable key, misses every absent key, and offers the read switch exactly once, with a default handle only
// for a miss. The views go on until the index has grown Growths times, or for their most rounds (TaggedKeyViews).
public sealed class ViewUnderWritersProbes
{
    private const int Growths = 4;

    private const long FirstGrowerKey = 800_000_000;

    [Theory]
    [MemberData(nameof(TaggedWriters.Kinds), MemberType = typeof(TaggedWriters))]
    public async Task Views_under_writers_that_never_pause_find_every_stable_key_and_miss_an_absent_key_after_one_lookup(string writers)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8, TaggedWriters.Seed);
        var uncounted = database.Set<IndexSchema.Uncounted>();

        await TaggedWriters.FillAsync(uncounted);

        var growths = GrowthCount.From(database, uncounted.EntityType);
        var views = TaggedKeyViews.Counting(database);
        var stop = false;
        var running = TaggedWriters.Start(database, writers, () => Volatile.Read(ref stop));
        var grower = OwnThread.Run(() => Grow(database, () => Volatile.Read(ref stop) || growths() >= Growths));
        var viewing = views.Start(() => growths() >= Growths);

        var failure = await Record.ExceptionAsync(() => viewing.WaitAsync(Bound));

        Volatile.Write(ref stop, true);
        await running.Running.WaitAsync(Bound);
        await grower.WaitAsync(Bound);
        Assert.Null(failure);

        Assert.True(growths() >= 1, "The index did not grow while the views ran.");
        views.AssertEachLookedUpOnce(await viewing);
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
