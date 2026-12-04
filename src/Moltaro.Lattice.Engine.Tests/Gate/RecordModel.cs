using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// A plain model of the state of the fixture, independent of the engine and of the managed reference: the
// live records by entity type and primary key, starting from the generated records of the full form. A
// step of the churn trace and a change of the write trace are applied to it with the rules any side
// enforces: a Replace or a Delete finds its root, an Insert does not, and the values of the two Unique
// indexes, Login of a user and Name of a role, stay distinct among the live roots. It never changes the
// shared generated records: a change replaces the record of the model by a changed copy.
internal sealed class RecordModel
{
    // The entity types in the order of the schema, which is the order the fixture generates them in.
    private static readonly string[] EntityTypes = ["User", "Group", "Role", "Setting"];

    // The unique index of each type that has one, by the field it indexes.
    private static readonly Dictionary<string, string> UniqueFields = new() { ["User"] = "Login", ["Role"] = "Name" };

    private readonly Dictionary<string, SortedDictionary<object, LatticeRecord>> _live = [];

    private readonly Dictionary<string, HashSet<string>> _unique = [];

    public RecordModel()
    {
        foreach (var entityType in EntityTypes)
        {
            var records = new SortedDictionary<object, LatticeRecord>(Comparer<object>.Create(CompareKeys));

            foreach (var record in GeneratedRecords.Of(FixtureForms.Full, entityType))
            {
                records.Add(record[record.EntityType.Key.Name]!, record);
            }

            _live.Add(entityType, records);
        }

        foreach (var (entityType, field) in UniqueFields)
        {
            _unique.Add(entityType, new HashSet<string>(_live[entityType].Values.Select(record => (string)record[field]!), StringComparer.Ordinal));
        }
    }

    // The live record of the type and key, or null.
    public LatticeRecord? Find(string entityType, object key) => _live[entityType].GetValueOrDefault(key);

    // How many roots of the type are live.
    public int Count(string entityType) => _live[entityType].Count;

    // The digest of the live records, in the order of the fixture: the types in the order of the schema,
    // each by its primary key.
    public string Digest() => ReferenceFixture.Digest(EntityTypes.SelectMany(entityType => _live[entityType].Values));

    // Applies the step, asserting that a side could apply it.
    public void Apply(ChurnStep step)
    {
        var live = _live[step.EntityType];
        var existing = live.GetValueOrDefault(step.Key);

        switch (step.Kind)
        {
            case ChurnStepKindEnum.Replace:
                Assert.True(existing is not null, $"A Replace of {step.EntityType} {step.Key} finds no root.");
                Assert.NotNull(step.Record);
                Put(step.EntityType, existing, step.Record);
                break;
            case ChurnStepKindEnum.Delete:
                Assert.True(existing is not null, $"A Delete of {step.EntityType} {step.Key} finds no root.");
                Assert.Null(step.Record);
                Put(step.EntityType, existing, null);
                break;
            case ChurnStepKindEnum.Insert:
                Assert.True(existing is null, $"An Insert of {step.EntityType} {step.Key} finds a root already there.");
                Assert.NotNull(step.Record);
                Put(step.EntityType, null, step.Record);
                break;
        }

        if (step.Record is { } record)
        {
            Assert.Equal(step.EntityType, record.EntityType.Name);
            Assert.Equal(step.Key, record[record.EntityType.Key.Name]);
        }
    }

    // Applies one change of the write trace and says whether it changed what the root held.
    public bool Apply(WriteChange change)
    {
        var existing = Find(change.EntityType, change.Key);
        Assert.True(existing is not null, $"A write of {change.EntityType} {change.Key} finds no root.");

        LatticeRecord changed;

        if (change.Record is { } saved)
        {
            Assert.Null(change.Field);
            Assert.Equal(change.Key, saved[saved.EntityType.Key.Name]);
            changed = saved;
        }
        else
        {
            Assert.NotNull(change.Field);
            changed = RecordValues.Copy(existing);
            changed[change.Field] = change.Value;
        }

        Put(change.EntityType, existing, changed);

        return !RecordValues.Equal(existing, changed);
    }

    private void Put(string entityType, LatticeRecord? existing, LatticeRecord? record)
    {
        var live = _live[entityType];

        if (_unique.TryGetValue(entityType, out var values))
        {
            var field = UniqueFields[entityType];

            if (existing is not null)
            {
                values.Remove((string)existing[field]!);
            }

            if (record is not null)
            {
                Assert.True(values.Add((string)record[field]!), $"{entityType} {record[record.EntityType.Key.Name]} takes the value of the Unique index {field} that another root holds.");
            }
        }

        var key = (existing ?? record)![(existing ?? record)!.EntityType.Key.Name]!;

        if (record is null)
        {
            live.Remove(key);
        }
        else
        {
            live[key] = record;
        }
    }

    // Keys of one type are all Int64 or all String; a String compares ordinally, as the fixture orders it.
    private static int CompareKeys(object? left, object? right) => (left, right) switch
    {
        (long a, long b) => a.CompareTo(b),
        (string a, string b) => string.CompareOrdinal(a, b),
        _ => throw new ArgumentException("The keys of one entity type are of one type."),
    };
}
