using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Reads;

// The figures of a read by key: the time of a read by key on the engine
// database, for the 100,000 users of UserDatabase, on one thread, alone and while a writer runs.
//
// Each series is timed as ReadSeries says, with keys drawn from the generator of the fixture, the
// same on every run. Reads by class return a FixtureUser, reads by name a record; both are given the
// key as an Int64, which neither boxes (Q51 of the open questions).
//
// The writer replaces users with the values they have, one after the other, on a thread of its own.
// No figure here judges a gate: the target of a small local read (docs/design/performance-requirements.md,
// "Accepted ordinary latency targets") is measured under a manifest of its own, at the load it names.
//
// The managed memory a read allocates is counted apart from the timed series, on the thread of the reads
// alone (GC.GetAllocatedBytesForCurrentThread), over the keys of a series after its warm-up.
//
// The same users with an Int64 and with a String version (VersionedUsers) are read alone, through the class
// and by name, for what a version adds to a read.
internal static class ReadByKeyScenario
{
    public const string Name = "read-by-key";

    // The seed of the keys of the reads, apart from the seed of the fixture.
    public const ulong KeySeed = 6;

    public static IReadOnlyList<string> Run()
    {
        using var users = UserDatabase.Load();

        var keys = users.Keys(KeySeed, ReadSeries.Reads);

        List<string> lines =
        [
            users.Fixture,
            users.Loaded,
            ReadSeries.Described($"keys drawn from 1 to {ReadSeries.Number(users.Count)} with seed {KeySeed}"),
            "",
            ReadSeries.Run("By class, alone", count => ByClass(users.ByClass, keys, count), writer: null),
            ReadSeries.Run("By class, with a writer", count => ByClass(users.ByClass, keys, count), users.ReplaceNext),
            ReadSeries.Run("By name, alone", count => ReadSeries.ByName(users.ByName, keys, count), writer: null),
            ReadSeries.Run("By name, with a writer", count => ReadSeries.ByName(users.ByName, keys, count), users.ReplaceNext),
            Allocated("By class, allocated", key => users.ByClass.Get(key), keys),
            Allocated("By name, allocated", key => users.ByName.Get(key), keys),
        ];

        // The same users with a version, each form in a database of its own, loaded once the series above
        // have run, so that they take nothing from them.
        lines.AddRange(VersionLines<Int64VersionedUser>("Int64", keys));
        lines.AddRange(VersionLines<StringVersionedUser>("String", keys));

        return lines;
    }

    // The reads of the users with a version of the form given, alone, through the class and by name: their
    // time and what they allocate.
    private static List<string> VersionLines<TUser>(string form, long[] keys)
        where TUser : class
    {
        using var users = VersionedUsers<TUser>.Load();

        return
        [
            "",
            users.Loaded,
            ReadSeries.Run($"{form} version, by class, alone", count => ReadSeries.ByClass(users.ByClass, keys, count), writer: null),
            ReadSeries.Run($"{form} version, by name, alone", count => ReadSeries.ByName(users.ByName, keys, count), writer: null),
            Allocated($"{form} version, by class, allocated", key => users.ByClass.Get(key), keys),
            Allocated($"{form} version, by name, allocated", key => users.ByName.Get(key), keys),
        ];
    }

    // The line of the managed bytes one read allocates on its thread, on average over the keys, after the
    // warm-up reads.
    internal static string Allocated(string title, Func<long, object?> read, long[] keys)
    {
        for (var index = 0; index < ReadSeries.WarmUp; index++)
        {
            read(keys[index]);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < keys.Length; index++)
        {
            if (read(keys[index]) is null)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var perRead = (allocated / (double)keys.Length).ToString("F1", CultureInfo.InvariantCulture);

        return $"{title}: {perRead} bytes per read, over {ReadSeries.Number(keys.Length)} reads";
    }

    // The ticks of each of the first count reads, through the class.
    private static long[] ByClass(ILatticeSet<FixtureUser> users, long[] keys, int count)
    {
        var times = new long[count];

        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var user = users.Get(keys[index]);

            times[index] = Stopwatch.GetTimestamp() - started;

            if (user is null)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }
        }

        return times;
    }
}
