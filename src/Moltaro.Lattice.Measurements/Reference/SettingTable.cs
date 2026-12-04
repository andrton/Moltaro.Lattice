using Kaos.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The settings of the reference: their rows; the primary index, a Dictionary from the Key presized to the
// settings of the fixture, the smaller of the two hash maps of the reference at that count
// (ManagedReference); and BySectionAndName, a RankedSet of the Section and the Name, compared in that
// order, and the slot of the row.
internal sealed class SettingTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool) : ReferenceTable<TText, TForm>(entityType, pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly RowTable<SettingRow<TText>> _rows = new(FixtureRecords.Settings);

    private readonly Dictionary<TextKey<TText, TForm>, int> _primary = new(FixtureRecords.Settings);

    private readonly RankedSet<(TextPair<TText, TForm> Key, int Slot)> _bySectionAndName = new();

    public override void Insert(LatticeRecord record)
    {
        var key = (string)record["Key"]!;

        if (_primary.ContainsKey(Key(key)))
        {
            throw Refused($"setting {key} exists");
        }

        var slot = _rows.Take();
        ref var row = ref _rows[slot];

        Fill(ref row, record);
        _primary.TryAdd(new(row.Key), slot);
        _bySectionAndName.Add((new(row.Section, row.Name), slot));
    }

    public override void Save(LatticeRecord record)
    {
        var key = (string)record["Key"]!;

        if (!_primary.TryGetValue(Key(key), out var slot))
        {
            throw Refused($"no setting {key}");
        }

        ref var row = ref _rows[slot];

        Removed(_bySectionAndName.Remove((new(row.Section, row.Name), slot)), "BySectionAndName");
        Fill(ref row, record);
        _bySectionAndName.Add((new(row.Section, row.Name), slot));
    }

    public override void Delete(object key)
    {
        if (!_primary.Remove(Key((string)key), out var slot))
        {
            throw Refused($"no setting {key}");
        }

        ref var row = ref _rows[slot];

        Removed(_bySectionAndName.Remove((new(row.Section, row.Name), slot)), "BySectionAndName");
        _rows.Free(slot);
    }

    public override LatticeRecord? Find(object key) => _primary.TryGetValue(Key((string)key), out var slot) ? Record(slot) : null;

    public override List<LatticeRecord> Exact(string index, string first, string? second) =>
        [.. Matching(_bySectionAndName, new TextPair<TText, TForm>(TForm.From(first), TForm.From(second!))).Select(Record)];

    public override List<LatticeRecord> Range(string index, string? first, string? from, int limit)
    {
        var section = TForm.From(first!);
        var lower = new TextPair<TText, TForm>(section, from is null ? TForm.Empty : TForm.From(from));
        var ofSection = From(_bySectionAndName, lower).TakeWhile(entry => TForm.Equal(entry.Key.First, section));

        return [.. ofSection.Take(limit).Select(entry => Record(entry.Slot))];
    }

    public override IEnumerable<LatticeRecord> Records()
    {
        var keys = new List<(TText Key, int Slot)>(_primary.Count);

        foreach (var (key, slot) in _primary)
        {
            keys.Add((key.Text, slot));
        }

        keys.Sort((left, right) => TForm.Compare(left.Key, right.Key));

        return keys.Select(key => Record(key.Slot));
    }

    public override object StoredText(object key, string field, string text)
    {
        if (_primary.TryGetValue(Key((string)key), out var slot))
        {
            ref var row = ref _rows[slot];

            if (field == "Section" && Text(row.Section) == text)
            {
                return row.Section;
            }

            if (field == "Options")
            {
                foreach (var option in row.Options)
                {
                    if (Text(option.Key) == text)
                    {
                        return option.Key;
                    }

                    if (Text(option.Value) == text)
                    {
                        return option.Value;
                    }
                }
            }
        }

        throw new ArgumentException($"Setting {key} does not hold {text} in {field}.", nameof(text));
    }

    public override void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        _rows.Attribute(attribution);

        var data = 0L;

        foreach (var (_, slot) in _primary)
        {
            ref var row = ref _rows[slot];

            // The keys and values of the options are the pool's; the row holds an array of pairs of
            // references to them.
            data += Bytes(row.Key, row.Name, row.Value) + ReferenceLayout.Array(typeof(KeyValuePair<TText, TText>), row.Options);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.Data, data);
        ReferenceLayout.PrimaryMap(attribution, _primary, _primary.Count);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.Indexes,
            ReferenceLayout.Tree(_bySectionAndName));
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata, RuntimeLayout.ObjectBytes(GetType()));
    }

    private void Fill(ref SettingRow<TText> row, LatticeRecord record)
    {
        row.Key = Keep(row.Key, (string)record["Key"]!);
        row.Section = Pool.Share((string)record["Section"]!);
        row.Name = Keep(row.Name, (string)record["Name"]!);
        row.Value = Keep(row.Value, (string)record["Value"]!);

        var options = ((IEnumerable<KeyValuePair<string, string>>)record["Options"]!)
            .Select(option => KeyValuePair.Create(Pool.Share(option.Key), Pool.Share(option.Value)))
            .ToArray();
        row.Options = row.Options is { } held && held.AsSpan().SequenceEqual(options) ? held : options;
    }

    private LatticeRecord Record(int slot)
    {
        ref var row = ref _rows[slot];

        return new LatticeRecord(EntityType)
        {
            ["Key"] = Text(row.Key),
            ["Section"] = Text(row.Section),
            ["Name"] = Text(row.Name),
            ["Value"] = Text(row.Value),
            ["Options"] = row.Options.ToDictionary(option => Text(option.Key), option => Text(option.Value), StringComparer.Ordinal),
        };
    }
}
