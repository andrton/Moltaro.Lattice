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
internal static class ViewByKeyScenario
{
    public const string Name = "view-by-key";

    // The fields of User, the first of which is the one field a series of one reads.
    private static readonly string[] SixFields = ["Id", "Login", "Email", "DisplayName", "Region", "IsActive"];

    public static IReadOnlyList<string> Run()
    {
        using var users = UserDatabase.Load();

        var keys = users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads);

        return
        [
            users.Fixture,
            users.Loaded,
            ReadSeries.Described($"keys drawn from 1 to {ReadSeries.Number(users.Count)} with seed {ReadByKeyScenario.KeySeed}"),
            "",
            .. Lines("Unversioned", users.ByName, keys),
        ];
    }

    // The views of the users of the set, of no field, of one and of all six.
    private static string[] Lines(string type, ILatticeSet users, long[] keys)
    {
        var six = SixFields.Select(users.EntityType.GetField).ToArray();

        return
        [
            ReadSeries.Run($"{type}, view of no field, alone", count => Views(users, [], keys, count), writer: null),
            ReadSeries.Run($"{type}, view of one field, alone", count => Views(users, six[..1], keys, count), writer: null),
            ReadSeries.Run($"{type}, view of six fields, alone", count => Views(users, six, keys, count), writer: null),
        ];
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
                _ => value.ByteLength,
            };
        }

        return sum;
    }
}
