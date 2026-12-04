using Arc.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The roles of the reference: their rows; the primary index, a hash map of Arc.Collections presized to
// the roles of the fixture; and the unique index ByName, an ordered map of Arc.Collections from the Name
// to the slot of the row.
internal sealed class RoleTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool) : ReferenceTable<TText, TForm>(entityType, pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly RowTable<RoleRow<TText>> _rows = new(FixtureRecords.Roles);

    private readonly UnorderedMapSlim<long, int> _primary = new(FixtureRecords.Roles);

    private readonly OrderedMap<TextKey<TText, TForm>, int> _byName = new();

    public override void Insert(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (_primary.ContainsKey(id) || _byName.ContainsKey(Key((string)record["Name"]!)))
        {
            throw Refused($"role {id} or its Name exists");
        }

        var slot = _rows.Take();
        ref var row = ref _rows[slot];

        Fill(ref row, record);
        _primary.TryAdd(id, slot);
        _byName.Add(new(row.Name), slot);
    }

    public override void Save(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (!_primary.TryGetValue(id, out var slot))
        {
            throw Refused($"no role {id}");
        }

        ref var row = ref _rows[slot];
        var name = Keep(row.Name, (string)record["Name"]!);

        if (!ReferenceEquals(name, row.Name) && _byName.ContainsKey(new TextKey<TText, TForm>(name)))
        {
            throw Refused($"another role holds the Name {record["Name"]}");
        }

        _byName.Remove(new(row.Name));
        Fill(ref row, record);
        _byName.Add(new(row.Name), slot);
    }

    public override void Delete(object key)
    {
        if (!_primary.Remove((long)key, out var slot))
        {
            throw Refused($"no role {key}");
        }

        _byName.Remove(new(_rows[slot].Name));
        _rows.Free(slot);
    }

    public override LatticeRecord? Find(object key) => _primary.TryGetValue((long)key, out var slot) ? Record(slot) : null;

    public override List<LatticeRecord> Exact(string index, string first, string? second) =>
        _byName.TryGetValue(Key(first), out var slot) ? [Record(slot)] : [];

    public override List<LatticeRecord> Range(string index, string? first, string? from, int limit)
    {
        var records = new List<LatticeRecord>();

        for (var node = _byName.GetLowerBound(Key(from!)); node is not null && records.Count < limit; node = node.Next)
        {
            records.Add(Record(node.Value));
        }

        return records;
    }

    public override IEnumerable<LatticeRecord> Records()
    {
        var keys = new List<(long Id, int Slot)>(_primary.Count);

        foreach (var (id, slot) in _primary)
        {
            keys.Add((id, slot));
        }

        keys.Sort((left, right) => left.Id.CompareTo(right.Id));

        return keys.Select(key => Record(key.Slot));
    }

    public override object StoredText(object key, string field, string text)
    {
        if (_primary.TryGetValue((long)key, out var slot) && field == "Permissions")
        {
            foreach (var permission in _rows[slot].Permissions)
            {
                if (Text(permission) == text)
                {
                    return permission;
                }
            }
        }

        throw new ArgumentException($"Role {key} does not hold {text} in {field}.", nameof(text));
    }

    public override void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        _rows.Attribute(attribution);

        var data = 0L;

        foreach (var (_, slot) in _primary)
        {
            ref var row = ref _rows[slot];

            // The permissions themselves are the pool's; the row holds an array of references to them.
            data += Bytes(row.Name) + ReferenceLayout.Array(typeof(TText), row.Permissions);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.Data, data);
        ReferenceLayout.PrimaryMap(attribution, _primary, _primary.Count);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.Indexes,
            ReferenceLayout.OrderedMap(_byName, typeof(OrderedMap<TextKey<TText, TForm>, int>.Node), _byName.Count));
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata, RuntimeLayout.ObjectBytes(GetType()));
    }

    private void Fill(ref RoleRow<TText> row, LatticeRecord record)
    {
        row.Id = (long)record["Id"]!;
        row.Name = Keep(row.Name, (string)record["Name"]!);

        // A Set keeps its members distinct; the record's set already does.
        var permissions = ((IEnumerable<string>)record["Permissions"]!).Distinct(StringComparer.Ordinal).Select(Pool.Share).ToArray();
        row.Permissions = row.Permissions is { } held && held.AsSpan().SequenceEqual(permissions) ? held : permissions;
    }

    private LatticeRecord Record(int slot)
    {
        ref var row = ref _rows[slot];

        return new LatticeRecord(EntityType)
        {
            ["Id"] = row.Id,
            ["Name"] = Text(row.Name),
            ["Permissions"] = row.Permissions.Select(Text).ToList(),
        };
    }
}
