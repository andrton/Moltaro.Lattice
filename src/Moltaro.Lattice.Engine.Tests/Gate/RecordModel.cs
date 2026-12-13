using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// A plain model of the state of the fixture, independent of the engine and of the managed reference: the
// live records by entity type and primary key, starting from the generated records of the full form. A
// change of the churn trace or of the write trace is applied to it with the rules any side
// enforces: an Assign, a Save or a Delete finds its root, an Insert does not, and the values of the two Unique
// indexes, Login of a user and Name of a role, stay distinct among the live roots. It never changes the
// shared generated records: a change replaces the record of the model by a changed copy. The tests of the
// traces and the tests of the sides both use it.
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
                records.Add(record[record.EntityType.PrimaryKey[0].Name]!, record);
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

    // The live records of the type, by primary key.
    public IEnumerable<LatticeRecord> Live(string entityType) => _live[entityType].Values;

    // Applies one change of the write trace or of the churn trace, asserting that a side could apply it,
    // and says whether it changed what the root held: a Delete or an Insert always does.
    public bool Apply(RootChange change)
    {
        var existing = Find(change.EntityType, change.Key);

        if (change.Kind == RootChangeKindEnum.Insert)
        {
            Assert.True(existing is null, $"An Insert of {change.EntityType} {change.Key} finds a root already there.");
        }
        else
        {
            Assert.True(existing is not null, $"A {change.Kind} of {change.EntityType} {change.Key} finds no root.");
        }

        LatticeRecord? changed;

        switch (change.Kind)
        {
            case RootChangeKindEnum.Assign:
                Assert.NotNull(change.Field);
                Assert.Null(change.Record);
                changed = RecordValues.Copy(existing!);
                changed[change.Field] = change.Value;
                break;
            case RootChangeKindEnum.Save:
            case RootChangeKindEnum.Insert:
                Assert.Null(change.Field);
                Assert.NotNull(change.Record);
                Assert.Equal(change.EntityType, change.Record.EntityType.Name);
                Assert.Equal(change.Key, change.Record[change.Record.EntityType.PrimaryKey[0].Name]);
                changed = change.Record;
                break;
            default:
                Assert.Null(change.Field);
                Assert.Null(change.Record);
                changed = null;
                break;
        }

        Put(change.EntityType, existing, changed);

        return existing is null || changed is null || !RecordValues.Equal(existing, changed);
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
                Assert.True(values.Add((string)record[field]!), $"{entityType} {record[record.EntityType.PrimaryKey[0].Name]} takes the value of the Unique index {field} that another root holds.");
            }
        }

        var key = (existing ?? record)![(existing ?? record)!.EntityType.PrimaryKey[0].Name]!;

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
