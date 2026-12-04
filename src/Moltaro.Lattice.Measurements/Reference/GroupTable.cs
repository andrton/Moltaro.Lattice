using Kaos.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The groups of the reference: their rows; the primary index, a Dictionary presized to the groups of the
// fixture, the smaller of the two hash maps of the reference at that count (ManagedReference); and
// ByName, a RankedSet of the Name and the slot of the row.
internal sealed class GroupTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool) : ReferenceTable<TText, TForm>(entityType, pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly RowTable<GroupRow<TText>> _rows = new(FixtureRecords.Groups);

    private readonly Dictionary<long, int> _primary = new(FixtureRecords.Groups);

    private readonly RankedSet<(TextKey<TText, TForm> Key, int Slot)> _byName = new();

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
        _byName.Add((new(row.Name), slot));
    }

    public override void Save(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (!_primary.TryGetValue(id, out var slot))
        {
            throw Refused($"no group {id}");
        }

        ref var row = ref _rows[slot];

        Removed(_byName.Remove((new(row.Name), slot)), "ByName");
        Fill(ref row, record);
        _byName.Add((new(row.Name), slot));
    }

    public override void Delete(object key)
    {
        if (!_primary.Remove((long)key, out var slot))
        {
            throw Refused($"no group {key}");
        }

        Removed(_byName.Remove((new(_rows[slot].Name), slot)), "ByName");
        _rows.Free(slot);
    }

    public override LatticeRecord? Find(object key) => _primary.TryGetValue((long)key, out var slot) ? Record(slot) : null;

    public override List<LatticeRecord> Exact(string index, string first, string? second) =>
        [.. Matching(_byName, Key(first)).Select(Record)];

    public override List<LatticeRecord> Range(string index, string? first, string? from, int limit) =>
        [.. From(_byName, Key(from!)).Take(limit).Select(entry => Record(entry.Slot))];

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
            ReferenceLayout.Tree(_byName));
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
