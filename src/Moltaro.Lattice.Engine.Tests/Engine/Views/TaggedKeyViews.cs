using Moltaro.Lattice.Access;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views;

// Views of the stable and the absent keys of TaggedWriters on a thread of its own, round after round, while the read
// switch counts its offers. Only these views may read the database, so every offer is one of theirs. A view looks its
// key up once and a miss is its answer (docs/design/arena-protocol.md, "What a read sees").
internal sealed class TaggedKeyViews
{
    private const int MostRounds = 2_000;

    private static readonly long[] Stable = [.. TaggedWriters.StableKeys];

    private static readonly long[] Absent = [.. TaggedWriters.AbsentKeys];

    private readonly EngineDatabase _database;

    private readonly ILatticeSet _records;

    private int _hits;

    private int _misses;

    private TaggedKeyViews(EngineDatabase database)
    {
        _database = database;
        _records = database.Set("Uncounted");
    }

    // Counts the offers from now on.
    public static TaggedKeyViews Counting(EngineDatabase database)
    {
        var views = new TaggedKeyViews(database);

        database.ArmReadSwitch(views.Offer);

        return views;
    }

    // Views every key once a round until enough holds after a round, or for MostRounds rounds, and returns what they
    // found and missed, and the rounds.
    public Task<(int Found, int Missed, int Rounds)> Start(Func<bool> enough) => OwnThread.Run(() =>
    {
        var (found, missed, rounds) = (0, 0, 0);

        while (rounds < MostRounds && (rounds == 0 || !enough()))
        {
            rounds++;

            foreach (var id in Stable)
            {
                if (_records.TryView(id, static view => view["Id"].Get<long>(), out var seen) && seen == id)
                {
                    found++;
                }
            }

            foreach (var id in Absent)
            {
                if (!_records.TryView(id, static view => view["Id"].Get<long>(), out _))
                {
                    missed++;
                }
            }
        }

        return (found, missed, rounds);
    });

    // Every view of a stable key found it and every view of an absent key missed it, each with one offer of the switch,
    // with a default handle only for a miss.
    public void AssertEachLookedUpOnce((int Found, int Missed, int Rounds) viewed)
    {
        Assert.Equal(viewed.Rounds * Stable.Length, viewed.Found);
        Assert.Equal(viewed.Rounds * Absent.Length, viewed.Missed);
        Assert.Equal(viewed.Rounds * Stable.Length, Volatile.Read(ref _hits));
        Assert.True(Volatile.Read(ref _misses) == viewed.Rounds * Absent.Length,
            $"The views offered the switch with a default handle {_misses} times, once for each of the {viewed.Rounds * Absent.Length} views of an absent key expected.");
    }

    private void Offer(RootHandle handle)
    {
        if (handle.Equals(default(RootHandle)))
        {
            Interlocked.Increment(ref _misses);
        }
        else
        {
            Interlocked.Increment(ref _hits);
        }

        _database.ArmReadSwitch(Offer);
    }
}
