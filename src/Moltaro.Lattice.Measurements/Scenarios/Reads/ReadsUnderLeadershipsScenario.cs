using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Persistence;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Reads;

// What the leaderships that wrote the data cost a read and a write of a Durable master: the users of read-by-key with an
// Int64 and with a String version, whose states 1, 100 and 1,000 masters wrote, 1,000 being the most a store keeps
// (LatticePersistenceHead.Leaderships). A revision and a version are made of the leadership too, and no read searches the
// line for it, so the three have to read alike, and as a build without leaderships does.
//
// The reads are those of read-by-key, and TryGet with the revision of the state. The write is a replace by name of one
// entity, awaited before the next, whose version the write before it wrote back. The store is in memory (BaseStore), so a
// commit takes none of the time, and no checkpoint runs beside the series.
internal static class ReadsUnderLeadershipsScenario
{
    public const string Name = "reads-under-leaderships";

    // The users the writes replace in turn, and how many reads of a series stand for one write.
    private const int Written = 1_000;

    private const int ReadsPerWrite = 10;

    private static readonly int[] Masters = [1, 100, 1_000];

    public static async Task<IReadOnlyList<string>> RunAsync() =>
        [.. await LinesAsync<Int64VersionedUser>("Int64"), "", .. await LinesAsync<StringVersionedUser>("String")];

    private static async Task<List<string>> LinesAsync<TUser>(string form)
        where TUser : class
    {
        var loaded = new BaseStore();
        LatticeSchema schema;
        int count;
        List<string> lines;

        using (var users = VersionedUsers<TUser>.Load(loaded))
        {
            schema = users.Schema;
            count = users.Count;
            lines = [users.Loaded, ReadSeries.Described($"keys drawn from 1 to {ReadSeries.Number(count)} with seed {ReadByKeyScenario.KeySeed}")];
        }

        var keys = ReadSeries.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads, count);

        foreach (var masters in Masters)
        {
            await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = loaded.WrittenBy(masters),
                Schema = schema,
                CheckpointJournalBytes = long.MaxValue,
                CheckpointAge = TimeSpan.FromDays(1),
            });

            var byClass = master.Set<TUser>();
            var byName = master.Set("User");
            var written = Enumerable.Range(1, Written).Select(id => byName.Get((long)id)!).ToArray();
            var title = $"{form} version, written by {ReadSeries.Number(masters)} masters";

            lines.Add(ReadSeries.Run($"{title}, by class, alone", reads => ReadSeries.ByClass(byClass, keys, reads), writer: null));
            lines.Add(ReadSeries.Run($"{title}, by name, alone", reads => ReadSeries.ByName(byName, keys, reads), writer: null));
            lines.Add(ReadSeries.Run($"{title}, TryGet with its revision, alone", reads => WithRevision(byClass, keys, reads), writer: null));
            lines.Add(ReadSeries.Run($"{title}, replace by name, alone", reads => Replaces(byName, written, reads / ReadsPerWrite), writer: null, "writes"));
        }

        return lines;
    }

    // The ticks of each of the first count reads that also return the revision of the state.
    private static long[] WithRevision<TUser>(ILatticeSet<TUser> users, long[] keys, int count)
        where TUser : class
    {
        var times = new long[count];

        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var found = users.TryGet(keys[index], out _, out var revision);

            times[index] = Stopwatch.GetTimestamp() - started;

            if (!found || revision == default)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }
        }

        return times;
    }

    // The ticks of each of so many replaces of the users given, one after the other.
    private static long[] Replaces(ILatticeSet users, LatticeRecord[] written, int count)
    {
        var times = new long[count];

        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();

            users.ReplaceAsync(written[index % written.Length]).AsTask().GetAwaiter().GetResult();
            times[index] = Stopwatch.GetTimestamp() - started;
        }

        return times;
    }
}
