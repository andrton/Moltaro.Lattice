using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Measurements.Workload;

// A new record of the entity type of a record with the same values, for a trace that writes a record
// that differs from one of the fixture in a few fields. A collection value is shared with the original,
// which no trace changes in place.
internal static class RecordCopies
{
    public static LatticeRecord Copy(LatticeRecord record)
    {
        var copy = new LatticeRecord(record.EntityType);

        foreach (var field in record.EntityType.Fields)
        {
            copy[field.Name] = record[field.Name];
        }

        return copy;
    }

    // The number a root of the fixture carries in its key: its identity, or for a setting the number of
    // its key setting-NNNNN.
    public static long Number(LatticeRecord record) => record[record.EntityType.PrimaryKey[0].Name] switch
    {
        long identity => identity,
        string key => long.Parse(key.AsSpan(key.IndexOf('-') + 1), provider: null),
        var other => throw new ArgumentException($"The key {other} is no key of the reference fixture.", nameof(record)),
    };
}
