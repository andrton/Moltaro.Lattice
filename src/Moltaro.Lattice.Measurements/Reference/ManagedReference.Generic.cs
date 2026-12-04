using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The managed reference holding its text in the form TForm gives: the tables of the four entity types of
// the fixture, which share one pool of text.
internal sealed class ManagedReference<TText, TForm> : ManagedReference
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly TextPool<TText, TForm> _pool = new();

    private readonly UserTable<TText, TForm> _users;

    // The tables in the order of the schema, and by the name of their entity type.
    private readonly ReferenceTable<TText, TForm>[] _tables;

    private readonly Dictionary<string, ReferenceTable<TText, TForm>> _byName;

    public ManagedReference(TextVariantEnum variant, LatticeSchema schema)
    {
        Name = variant.ToString();
        _users = new UserTable<TText, TForm>(EntityType(schema, "User"), _pool);
        _tables =
        [
            _users,
            new GroupTable<TText, TForm>(EntityType(schema, "Group"), _pool),
            new RoleTable<TText, TForm>(EntityType(schema, "Role"), _pool),
            new SettingTable<TText, TForm>(EntityType(schema, "Setting"), _pool),
        ];
        _byName = _tables.ToDictionary(table => table.EntityType.Name, StringComparer.Ordinal);
    }

    public override string Name { get; }

    public override ReadAnswer Read(ReadRequest request)
    {
        var table = _byName[request.EntityType];

        return request.Class switch
        {
            ReadClassEnum.Identifier => ReadAnswer.Of(table.Find(request.Identifier!) is { } record ? [record] : []),
            ReadClassEnum.ExactIndex => ReadAnswer.Of(table.Exact(request.Index!, request.First!, request.Second)),
            ReadClassEnum.Range => ReadAnswer.Of(table.Range(request.Index!, request.First, request.From, ReadMix.RangeLimit)),
            _ => ReadAnswer.OfView(_users.View((long)request.Identifier!)),
        };
    }

    // Applies the changes one after another. The reference refuses only what no trace gives, a missing
    // root or a value a unique index holds, as a fault of the harness, so a refused batch ends the run and
    // no state of it is read.
    public override ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        foreach (var change in changes)
        {
            var table = _byName[change.EntityType];

            switch (change.Kind)
            {
                case RootChangeKindEnum.Assign:
                    var record = table.Find(change.Key) ?? throw new InvalidOperationException($"The managed reference has no {change.EntityType} {change.Key} to assign.");
                    record[change.Field!] = change.Value;
                    table.Save(record);
                    break;
                case RootChangeKindEnum.Save:
                    table.Save(change.Record!);
                    break;
                case RootChangeKindEnum.Insert:
                    table.Insert(change.Record!);
                    break;
                default:
                    table.Delete(change.Key);
                    break;
            }
        }

        return ValueTask.CompletedTask;
    }

    public override IEnumerable<LatticeRecord> Records() => _tables.SelectMany(table => table.Records());

    public override object StoredText(string entityType, object key, string field, string text) =>
        _byName[entityType].StoredText(key, field, text);

    public override Dictionary<FootprintComponentEnum, long> Attribute()
    {
        var attribution = new Dictionary<FootprintComponentEnum, long>();

        foreach (var table in _tables)
        {
            table.Attribute(attribution);
        }

        _pool.Attribute(attribution);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata,
            RuntimeLayout.ObjectBytes(GetType()) + RuntimeLayout.ArrayBytes(typeof(object), _tables.Length) + ReferenceLayout.Container(_byName));

        return attribution;
    }

    protected override void Load(IEnumerable<LatticeRecord> fixture)
    {
        foreach (var record in fixture)
        {
            _byName[record.EntityType.Name].Insert(record);
        }
    }

    private static LatticeEntityType EntityType(LatticeSchema schema, string name) =>
        schema.TryGetEntityType(name, out var entityType)
            ? entityType
            : throw new ArgumentException($"The schema has no entity type {name}; it is not the full form of the reference fixture.", nameof(schema));
}
