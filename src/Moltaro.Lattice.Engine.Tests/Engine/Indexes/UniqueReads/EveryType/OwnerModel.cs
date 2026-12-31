using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.EveryType;

// The entities one seed gives, as plain rows, of which no two have one complete set of values in any of the indexes, all of
// them unique. Either each index holds one field, and there is one for every field that can be null, or they hold two to
// twenty-eight. Many rows differ from another one in a single field of an index.
internal sealed class OwnerModel<TKey>
    where TKey : notnull
{
    private const int Most = 60;

    private readonly List<EveryRow> _rows = [];

    private readonly Func<int, TKey> _keyOf;

    private int _lastKey;

    public OwnerModel(int seed, bool isWide, string keyType, Func<int, TKey> keyOf)
    {
        Seed = seed;
        Random = new Random(seed);
        _keyOf = keyOf;
        Encoding = seed % 2 == 0 ? "Utf8" : "Utf16";
        Indexes = isWide ? WideIndexes() : [.. EveryField.All.Where(field => field.Nullable).Select(field => new EveryIndex($"By{field.Name}", [field], Unique: true))];
        Schema = EverySchema.Compile<TKey>(keyType, Encoding, Indexes);
    }

    public int Seed { get; }

    public Random Random { get; }

    public string Encoding { get; }

    public IReadOnlyList<EveryIndex> Indexes { get; }

    public LatticeSchema Schema { get; }

    public IReadOnlyList<EveryRow> Rows => _rows;

    // How many reads by each index found an entity, found none and were refused for a null.
    public Dictionary<string, (int Found, int Absent, int Refused)> Tally { get; } = [];

    // The rows one write leaves in place of others, by their keys, a null for a delete; empty when a unique index would refuse
    // every write tried.
    public IReadOnlyList<(TKey Id, EveryRow? Row, bool IsNew)> NextWrite()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var write = Propose();
            var after = _rows.Where(row => !write.Any(member => member.Id.Equals(row.Id))).Concat(write.Select(member => member.Row).OfType<EveryRow>()).ToList();

            if (write.Select(member => member.Row).OfType<EveryRow>().All(row => IsAllowed(row, after)))
            {
                _rows.Clear();
                _rows.AddRange(after);

                return write;
            }
        }

        return [];
    }

    // Values for every field of an index: those of a row, or of a row with one of them changed, so that most have no owner.
    public (EveryIndex Index, object?[] Values) NextKey()
    {
        var index = Indexes[Random.Next(Indexes.Count)];
        var values = index.Fields.Select(field => _rows[Random.Next(_rows.Count)][field]).ToArray();

        if (Random.Next(8) != 0)
        {
            var row = _rows[Random.Next(_rows.Count)];
            values = [.. index.Fields.Select(field => row[field])];
        }

        if (Random.Next(3) == 0)
        {
            var place = Random.Next(values.Length);
            values[place] = index.Fields[place].Pool[Random.Next(index.Fields[place].Pool.Length)];
        }

        return (index, values);
    }

    // The entity that has the values, or null.
    public EveryRow? OwnerOf(EveryIndex index, object?[] values) =>
        _rows.SingleOrDefault(row => index.Fields.Index().All(part => row[part.Item] is { } value && part.Item.Compare(value, values[part.Index]) == 0));

    public string On(string node) => $"Seed {Seed}, {Encoding}, on the {node}";

    private EveryIndex[] WideIndexes()
    {
        var fields = EveryField.All.ToArray();
        Random.Shuffle(fields);
        var indexes = new List<EveryIndex>();
        var next = 0;

        foreach (var width in new[] { 2, 3, 4, 5, 14 })
        {
            indexes.Add(new EveryIndex($"By{width}", fields[next..(next + width)], Unique: true));
            next += width;
        }

        Random.Shuffle(fields);

        return [.. indexes, new EveryIndex("By6", fields[..6], Unique: true), new EveryIndex("ByAll", fields, Unique: true)];
    }

    private List<(TKey Id, EveryRow? Row, bool IsNew)> Propose()
    {
        if (_rows.Count < 20 || (_rows.Count < Most && Random.Next(3) == 0))
        {
            return [New(NextRow())];
        }

        var place = Random.Next(_rows.Count);
        var one = _rows[place];
        var other = _rows[(place + Random.Next(1, _rows.Count)) % _rows.Count];
        var index = Indexes[Random.Next(Indexes.Count)];

        return Random.Next(8) switch
        {
            // The values of an index change places between two entities.
            0 => [Changed(one, index, other), Changed(other, index, one)],

            // One entity is deleted and a new one has all its values.
            1 => [((TKey)one.Id, null, false), New(new Dictionary<string, object?>(one.Values))],

            // One is deleted and another takes its values of an index.
            2 => [Changed(other, index, one), ((TKey)one.Id, null, false)],

            // One field changes, to a value or to none.
            _ => [Changed(one, new EveryIndex("", [EveryField.All[Random.Next(EveryField.All.Count)]], false), null)],
        };
    }

    private (TKey, EveryRow?, bool) New(Dictionary<string, object?> values)
    {
        var id = _keyOf(++_lastKey);

        return (id, EveryRow.Of(id, values), true);
    }

    private (TKey, EveryRow?, bool) Changed(EveryRow row, EveryIndex index, EveryRow? from)
    {
        var values = new Dictionary<string, object?>(row.Values);

        foreach (var field in index.Fields)
        {
            values[field.Name] = from is null ? ValueOf(field) : from[field];
        }

        return ((TKey)row.Id, EveryRow.Of(row.Id, values), false);
    }

    // Another row with one field of each index changed, or a row of its own.
    private Dictionary<string, object?> NextRow()
    {
        if (_rows.Count == 0 || Random.Next(3) == 0)
        {
            return EveryField.All.ToDictionary(field => field.Name, ValueOf);
        }

        var values = new Dictionary<string, object?>(_rows[Random.Next(_rows.Count)].Values);

        foreach (var index in Indexes)
        {
            var field = index.Fields[Random.Next(index.Fields.Count)];
            values[field.Name] = ValueOf(field);
        }

        return values;
    }

    // Of an index of one field most entities have no value, since it has few.
    private object? ValueOf(EveryField field) =>
        field.Nullable && Random.Next(40) < (Indexes[0].Fields.Count == 1 ? 36 : 1) ? null : field.Pool[Random.Next(field.Pool.Length)];

    private bool IsAllowed(EveryRow row, List<EveryRow> rows) =>
        Indexes.All(index => index.Fields.Any(field => row[field] is null) || rows.Count(other => HasKeyOf(index, other, row)) == 1);

    private static bool HasKeyOf(EveryIndex index, EveryRow row, EveryRow other) => index.Fields.All(field => field.Compare(row[field], other[field]) == 0);
}
