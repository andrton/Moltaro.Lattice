using Arc.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The users of the reference: their rows; the primary index, a hash map of Arc.Collections presized to
// the users of the fixture; the unique index ByLogin, an ordered map, and ByEmail and ByRegionAndLogin,
// ordered multimaps of Arc.Collections, each from its key to the slot of the row.
internal sealed class UserTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool) : ReferenceTable<TText, TForm>(entityType, pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly RowTable<UserRow<TText>> _rows = new(FixtureRecords.Users);

    private readonly UnorderedMapSlim<long, int> _primary = new(FixtureRecords.Users);

    private readonly OrderedMap<TextKey<TText, TForm>, int> _byLogin = new();

    private readonly OrderedMultiMap<TextKey<TText, TForm>, int> _byEmail = new();

    private readonly OrderedMultiMap<TextPair<TText, TForm>, int> _byRegionAndLogin = new();

    public override void Insert(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (_primary.ContainsKey(id) || _byLogin.ContainsKey(Key((string)record["Login"]!)))
        {
            throw Refused($"user {id} or its Login exists");
        }

        var slot = _rows.Take();
        ref var row = ref _rows[slot];

        Fill(ref row, record);
        _primary.TryAdd(id, slot);
        AddIndexes(ref row, slot);
    }

    public override void Save(LatticeRecord record)
    {
        var id = (long)record["Id"]!;

        if (!_primary.TryGetValue(id, out var slot))
        {
            throw Refused($"no user {id}");
        }

        ref var row = ref _rows[slot];
        var login = Keep(row.Login, (string)record["Login"]!);

        if (!ReferenceEquals(login, row.Login) && _byLogin.ContainsKey(new TextKey<TText, TForm>(login)))
        {
            throw Refused($"another user holds the Login {record["Login"]}");
        }

        RemoveIndexes(ref row, slot);
        Fill(ref row, record);
        AddIndexes(ref row, slot);
    }

    public override void Delete(object key)
    {
        if (!_primary.Remove((long)key, out var slot))
        {
            throw Refused($"no user {key}");
        }

        RemoveIndexes(ref _rows[slot], slot);
        _rows.Free(slot);
    }

    public override LatticeRecord? Find(object key) => _primary.TryGetValue((long)key, out var slot) ? Record(slot) : null;

    // What a view of the user reads, or null when there is none.
    public string? View(long id)
    {
        if (!_primary.TryGetValue(id, out var slot))
        {
            return null;
        }

        ref var row = ref _rows[slot];

        return ReadAnswer.ViewContent(Text(row.Login), Text(row.Region), row.Groups[0]);
    }

    public override List<LatticeRecord> Exact(string index, string first, string? second)
    {
        var key = Key(first);

        switch (index)
        {
            case "ByLogin":
                return _byLogin.TryGetValue(key, out var slot) ? [Record(slot)] : [];
            case "ByEmail":
                return [.. Slots(_byEmail.EnumerateValues(key)).Select(Record)];
            default:
                var pair = new TextPair<TText, TForm>(key.Text, TForm.From(second!));

                return [.. Slots(_byRegionAndLogin.EnumerateValues(pair)).Select(Record)];
        }
    }

    public override List<LatticeRecord> Range(string index, string? first, string? from, int limit)
    {
        var records = new List<LatticeRecord>();

        switch (index)
        {
            case "ByRegionAndLogin":
                var region = TForm.From(first!);
                var lower = new TextPair<TText, TForm>(region, from is null ? TForm.Empty : TForm.From(from));

                for (var node = _byRegionAndLogin.GetLowerBound(lower); node is not null && records.Count < limit && TForm.Equal(node.Key.First, region); node = node.Next)
                {
                    records.Add(Record(node.Value));
                }

                break;
            case "ByLogin":
                for (var node = _byLogin.GetLowerBound(Key(from!)); node is not null && records.Count < limit; node = node.Next)
                {
                    records.Add(Record(node.Value));
                }

                break;
            default:
                for (var node = _byEmail.GetLowerBound(Key(from!)); node is not null && records.Count < limit; node = node.Next)
                {
                    records.Add(Record(node.Value));
                }

                break;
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
        if (!_primary.TryGetValue((long)key, out var slot) || field != "Region" || Text(_rows[slot].Region) != text)
        {
            throw new ArgumentException($"User {key} does not hold {text} in {field}.", nameof(text));
        }

        return _rows[slot].Region;
    }

    public override void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        _rows.Attribute(attribution);

        var data = 0L;

        foreach (var (_, slot) in _primary)
        {
            ref var row = ref _rows[slot];
            data += Bytes(row.Login, row.Email, row.DisplayName) + ReferenceLayout.Array(typeof(long), row.Groups);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.Data, data);
        ReferenceLayout.PrimaryMap(attribution, _primary, _primary.Count);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.Indexes,
            ReferenceLayout.OrderedMap(_byLogin, typeof(OrderedMap<TextKey<TText, TForm>, int>.Node), _byLogin.Count) +
            ReferenceLayout.OrderedMap(_byEmail, typeof(OrderedMultiMap<TextKey<TText, TForm>, int>.Node), _byEmail.Count) +
            ReferenceLayout.OrderedMap(_byRegionAndLogin, typeof(OrderedMultiMap<TextPair<TText, TForm>, int>.Node), _byRegionAndLogin.Count));
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata, RuntimeLayout.ObjectBytes(GetType()));
    }

    private void Fill(ref UserRow<TText> row, LatticeRecord record)
    {
        row.Id = (long)record["Id"]!;
        row.Login = Keep(row.Login, (string)record["Login"]!);
        row.Email = Keep(row.Email, (string)record["Email"]!);
        row.DisplayName = Keep(row.DisplayName, (string)record["DisplayName"]!);
        row.Region = Pool.Share((string)record["Region"]!);
        row.IsActive = (bool)record["IsActive"]!;

        var groups = (IReadOnlyCollection<long>)record["Groups"]!;
        row.Groups = row.Groups is { } held && held.AsSpan().SequenceEqual([.. groups]) ? held : [.. groups];
    }

    private void AddIndexes(ref UserRow<TText> row, int slot)
    {
        _byLogin.Add(new(row.Login), slot);
        _byEmail.Add(new(row.Email), slot);
        _byRegionAndLogin.Add(new(row.Region, row.Login), slot);
    }

    private void RemoveIndexes(ref UserRow<TText> row, int slot)
    {
        _byLogin.Remove(new(row.Login));
        _byEmail.RemoveNode(_byEmail.FindNode(new(row.Email), slot)!);
        _byRegionAndLogin.RemoveNode(_byRegionAndLogin.FindNode(new(row.Region, row.Login), slot)!);
    }

    private LatticeRecord Record(int slot)
    {
        ref var row = ref _rows[slot];

        return new LatticeRecord(EntityType)
        {
            ["Id"] = row.Id,
            ["Login"] = Text(row.Login),
            ["Email"] = Text(row.Email),
            ["DisplayName"] = Text(row.DisplayName),
            ["Region"] = Text(row.Region),
            ["IsActive"] = row.IsActive,
            ["Groups"] = row.Groups.ToList(),
        };
    }

    private static List<int> Slots(OrderedMultiMap<TextKey<TText, TForm>, int>.MatchedValueEnumerable values)
    {
        var slots = new List<int>();

        foreach (var slot in values)
        {
            slots.Add(slot);
        }

        return slots;
    }

    private static List<int> Slots(OrderedMultiMap<TextPair<TText, TForm>, int>.MatchedValueEnumerable values)
    {
        var slots = new List<int>();

        foreach (var slot in values)
        {
            slots.Add(slot);
        }

        return slots;
    }
}
