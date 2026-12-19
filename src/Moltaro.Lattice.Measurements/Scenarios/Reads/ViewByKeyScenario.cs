using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Reads;

// The figures of a view by key (TryView), by name: the time of a view of the users of UserDatabase, on one
// thread, alone, with the keys of read-by-key. A view allocates nothing, so what its views of values cost
// shows in its time. Each series reads another number of fields: none, which leaves the view of the entity
// alone, one, and all six, so that the difference between the series gives the cost of one view of a value.
// A field is addressed by its LatticeField, found without a search by name, and read without a copy: a
// scalar through Get, a text through its ByteLength.
//
// The same users with an Int64 and with a String version (VersionedUsers) are viewed the same way, and with
// their version as well, read as an application reads it: an Int64 one through Get, a String one through
// GetString, which allocates its text. A view of a type without a version is in the series as well, so that
// what every view of a value pays is told apart from what only the view of a version pays.
internal static class ViewByKeyScenario
{
    public const string Name = "view-by-key";

    // The fields of User, the first of which is the one field a series of one reads.
    private static readonly string[] SixFields = ["Id", "Login", "Email", "DisplayName", "Region", "IsActive"];

    public static IReadOnlyList<string> Run()
    {
        using var users = UserDatabase.Load();

        var keys = users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads);

        List<string> lines =
        [
            users.Fixture,
            users.Loaded,
            ReadSeries.Described($"keys drawn from 1 to {ReadSeries.Number(users.Count)} with seed {ReadByKeyScenario.KeySeed}"),
            "",
            .. Lines("Unversioned", users.ByName, keys),
        ];

        // The same users with a version, each form in a database of its own, loaded once the series above
        // have run, so that they take nothing from them.
        lines.AddRange(VersionLines<Int64VersionedUser>("Int64", keys));
        lines.AddRange(VersionLines<StringVersionedUser>("String", keys));

        return lines;
    }

    private static List<string> VersionLines<TUser>(string form, long[] keys)
        where TUser : class
    {
        using var users = VersionedUsers<TUser>.Load();

        return ["", users.Loaded, .. Lines($"{form} version", users.ByName, keys)];
    }

    // The views of the users of the set, of no field, of one and of all six; of a type with a version, also
    // of the six and the version.
    private static List<string> Lines(string type, ILatticeSet users, long[] keys)
    {
        var six = SixFields.Select(users.EntityType.GetField).ToArray();

        List<string> lines =
        [
            ReadSeries.Run($"{type}, view of no field, alone", count => Views(users, [], keys, count), writer: null),
            ReadSeries.Run($"{type}, view of one field, alone", count => Views(users, six[..1], keys, count), writer: null),
            ReadSeries.Run($"{type}, view of six fields, alone", count => Views(users, six, keys, count), writer: null),
        ];

        if (users.EntityType.Version is { } version)
        {
            lines.Add(ReadSeries.Run($"{type}, view of six fields and the version, alone", count => Views(users, [.. six, version], keys, count), writer: null));
        }

        return lines;
    }

    // The ticks of each of the first count views, each of which reads the fields given.
    private static long[] Views(ILatticeSet users, LatticeField[] fields, long[] keys, int count)
    {
        var times = new long[count];

        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var found = users.TryView(keys[index], fields, static (view, fields) => Read(view, fields), out _);

            times[index] = Stopwatch.GetTimestamp() - started;

            if (!found)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }
        }

        return times;
    }

    // Reads each field given in place and returns a sum of what it read, which the view returns, so that
    // no read is left out.
    private static long Read(LatticeRecordView view, LatticeField[] fields)
    {
        var sum = 0L;

        foreach (var field in fields)
        {
            var value = view[field];

            sum += value.Declaration.Type switch
            {
                LatticeFieldTypeEnum.Int64 => value.Get<long>(),
                LatticeFieldTypeEnum.Boolean => value.Get<bool>() ? 1 : 0,
                _ when field == view.EntityType.Version => value.GetString().Length,
                _ => value.ByteLength,
            };
        }

        return sum;
    }
}
