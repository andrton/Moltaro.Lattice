using Arc.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The groups of the reference: their rows; the primary index, a hash map of Arc.Collections presized to
// the groups of the fixture; and ByName, an ordered multimap of Arc.Collections from the Name to the slot
// of the row.
internal sealed class GroupTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool) : ReferenceTable<TText, TForm>(entityType, pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly RowTable<GroupRow<TText>> _rows = new(FixtureRecords.Groups);

    private readonly UnorderedMapSlim<long, int> _primary = new(FixtureRecords.Groups);

    private readonly OrderedMultiMap<TextKey<TText, TForm>, int> _byName = new();

    public override void Insert(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (_primary.ContainsKey(id))
        {
            throw Refused($"group {id} exists");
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
            throw Refused($"no group {id}");
        }

        ref var row = ref _rows[slot];

        _byName.RemoveNode(_byName.FindNode(new(row.Name), slot)!);
        Fill(ref row, record);
        _byName.Add(new(row.Name), slot);
    }

    public override void Delete(object key)
    {
        if (!_primary.Remove((long)key, out var slot))
        {
            throw Refused($"no group {key}");
        }

        _byName.RemoveNode(_byName.FindNode(new(_rows[slot].Name), slot)!);
        _rows.Free(slot);
    }

    public override LatticeRecord? Find(object key) => _primary.TryGetValue((long)key, out var slot) ? Record(slot) : null;

    public override List<LatticeRecord> Exact(string index, string first, string? second)
    {
        var records = new List<LatticeRecord>();

        foreach (var slot in _byName.EnumerateValues(Key(first)))
        {
            records.Add(Record(slot));
        }

        return records;
    }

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

    public override object StoredText(object key, string field, string text) =>
        throw new ArgumentException($"A group shares no text; it holds none of {text} in {field}.", nameof(field));

    public override void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        _rows.Attribute(attribution);

        var data = 0L;

        foreach (var (_, slot) in _primary)
        {
            ref var row = ref _rows[slot];
            data += Bytes(row.Name) + ReferenceLayout.Array(typeof(long), row.Roles);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.Data, data);
        ReferenceLayout.PrimaryMap(attribution, _primary, _primary.Count);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.Indexes,
            ReferenceLayout.OrderedMap(_byName, typeof(OrderedMultiMap<TextKey<TText, TForm>, int>.Node), _byName.Count));
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata, RuntimeLayout.ObjectBytes(GetType()));
    }

    private static void Fill(ref GroupRow<TText> row, LatticeRecord record)
    {
        row.Id = (long)record["Id"]!;
        row.Name = Keep(row.Name, (string)record["Name"]!);

        var roles = (IReadOnlyCollection<long>)record["Roles"]!;
        row.Roles = row.Roles is { } held && held.AsSpan().SequenceEqual([.. roles]) ? held : [.. roles];
    }

    private LatticeRecord Record(int slot)
    {
        ref var row = ref _rows[slot];

        return new LatticeRecord(EntityType)
        {
            ["Id"] = row.Id,
            ["Name"] = Text(row.Name),
            ["Roles"] = row.Roles.ToList(),
        };
    }
}
