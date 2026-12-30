using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// What one seed gives: indexes of one to fourteen fields that cover nearly every field of EveryType, one of them unique, a
// schema with them, and rows of which many differ in one or two fields of one index, so that a set has matches.
internal sealed class EveryData<TKey>
    where TKey : notnull
{
    private static readonly int[] Widths = [1, 2, 4, 5, 6, 9, 14];

    private readonly Random _random;

    // The few values of each field the rows choose from.
    private readonly Dictionary<string, object[]> _values = [];

    private readonly List<EveryRow> _rows = [];

    private readonly Func<int, TKey> _keyOf;

    public EveryData(int seed, int rows, string keyType, Func<int, TKey> keyOf)
    {
        _random = new Random(seed);
        _keyOf = keyOf;
        Seed = seed;
        Encoding = seed % 2 == 0 ? "Utf8" : "Utf16";

        foreach (var field in EveryField.All)
        {
            var pool = field.Pool.ToArray();
            _random.Shuffle(pool);
            _values.Add(field.Name, pool[..Math.Min(3, pool.Length)]);
        }

        Indexes = MakeIndexes();
        Schema = Compile(keyType);

        for (var attempt = 0; _rows.Count < rows && attempt < 4 * rows; attempt++)
        {
            Add(NextRow(attempt + 1));
        }
    }

    public int Seed { get; }

    public string Encoding { get; }

    public IReadOnlyList<EveryIndex> Indexes { get; }

    public LatticeSchema Schema { get; }

    public IReadOnlyList<EveryRow> Rows => _rows;

    public Random Random => _random;

    // Gives a row other values in one or two fields of one index, as a write does; the row it was and the one it is, or null
    // when a unique index would refuse it.
    public EveryRow? Change()
    {
        var place = _random.Next(_rows.Count);
        var changed = Mutate(_rows[place], _rows[place].Id);

        if (!IsAllowed(changed))
        {
            return null;
        }

        _rows[place] = changed;

        return changed;
    }

    public EveryRow Remove()
    {
        var place = _random.Next(_rows.Count);
        var removed = _rows[place];
        _rows.RemoveAt(place);

        return removed;
    }

    // A search that begins with the values of a row, so that most have matches, with a set of up to seven values.
    public EverySearch NextSearch()
    {
        var index = Indexes[_random.Next(Indexes.Count)];
        var row = _rows[_random.Next(_rows.Count)];
        var width = index.Fields.Count;
        var count = _random.Next(2) == 0 ? width : _random.Next(1, width + 1);
        object?[] values = [.. index.Fields.Take(count).Select(field => row[field])];
        var hasSet = _random.Next(5) != 0;
        var place = hasSet ? _random.Next(count) : count;
        var ranged = count < width && _random.Next(5) < 2;

        return new EverySearch(
            index,
            values[..place],
            hasSet ? SetWith(index.Fields[place], values[place]) : null,
            hasSet ? values[(place + 1)..] : [],
            ranged ? End(index.Fields[count], isNeeded: false) : null,
            ranged ? End(index.Fields[count], isNeeded: true) : null);
    }

    private object?[] SetWith(EveryField field, object? value)
    {
        if (_random.Next(25) == 0)
        {
            return [];
        }

        var set = new List<object?>();

        if (_random.Next(8) != 0)
        {
            set.Add(value);
        }

        for (var more = _random.Next(6); more >= 0; more--)
        {
            set.Add(_random.Next(4) switch
            {
                0 => field.Pool[_random.Next(field.Pool.Length)],
                1 when field.Nullable => null,
                _ => _values[field.Name][_random.Next(_values[field.Name].Length)],
            });
        }

        var values = set.ToArray();
        _random.Shuffle(values);

        return values;
    }

    // The upper end is there always, the lower one half of the time.
    private (object, bool)? End(EveryField field, bool isNeeded) =>
        isNeeded || _random.Next(2) == 0 ? (field.Pool[_random.Next(field.Pool.Length)], _random.Next(2) == 0) : null;

    private EveryIndex[] MakeIndexes()
    {
        var fields = EveryField.All.ToArray();
        _random.Shuffle(fields);
        var next = 0;
        var indexes = new EveryIndex[Widths.Length];

        foreach (var (place, width) in Widths.Index())
        {
            if (next + width > fields.Length)
            {
                _random.Shuffle(fields);
                next = 0;
            }

            indexes[place] = new EveryIndex($"By{width}", fields[next..(next + width)], Unique: width == 5);
            next += width;
        }

        return indexes;
    }

    private EveryRow NextRow(int number)
    {
        if (_rows.Count > 0 && _random.Next(5) != 0)
        {
            return Mutate(_rows[_random.Next(_rows.Count)], _keyOf(number));
        }

        return EveryRow.Of(_keyOf(number), EveryField.All.ToDictionary(field => field.Name, ValueOf));
    }

    private EveryRow Mutate(EveryRow row, object id)
    {
        var values = new Dictionary<string, object?>(row.Values);
        var index = Indexes[_random.Next(Indexes.Count)];

        for (var change = _random.Next(1, 3); change > 0; change--)
        {
            var field = index.Fields[_random.Next(index.Fields.Count)];
            values[field.Name] = ValueOf(field);
        }

        return EveryRow.Of(id, values);
    }

    private object? ValueOf(EveryField field) =>
        field.Nullable && _random.Next(6) == 0 ? null : _values[field.Name][_random.Next(_values[field.Name].Length)];

    private void Add(EveryRow row)
    {
        if (IsAllowed(row))
        {
            _rows.Add(row);
        }
    }

    // A unique index lets any number of rows share a key with a null.
    private bool IsAllowed(EveryRow row) =>
        Indexes.Where(index => index.Unique).All(index =>
            index.Fields.Any(field => row[field] is null)
            || !_rows.Any(other => !other.Id.Equals(row.Id) && index.Fields.All(field => field.Compare(row[field], other[field]) == 0)));

    private LatticeSchema Compile(string keyType) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{Encoding}}",
          "Enums": [
            {
              "Id": 1, "Name": "Level", "UnderlyingType": "Int16",
              "Members": [ { "Name": "Lowest", "Value": -300 }, { "Name": "Low", "Value": -2 }, { "Name": "High", "Value": 5 }, { "Name": "Highest", "Value": 300 } ]
            },
            {
              "Id": 2, "Name": "Wide", "UnderlyingType": "UInt64",
              "Members": [ { "Name": "One", "Value": 1 }, { "Name": "Above", "Value": 9223372036854775813 }, { "Name": "Last", "Value": 18446744073709551615 } ]
            }
          ],
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Home", "ClrType": "{{typeof(EveryHome).FullName}}",
              "Fields": [ { "Id": 1, "Name": "City", "Type": "String" }, { "Id": 2, "Name": "Zip", "Type": "Int32", "Nullable": true } ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Every", "ClrType": "{{typeof(EveryType<TKey>).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "{{keyType}}" },
                { "Id": 2, "Name": "Boolean", "Type": "Boolean", "Nullable": true },
                { "Id": 3, "Name": "Int8", "Type": "Int8", "Nullable": true },
                { "Id": 4, "Name": "UInt8", "Type": "UInt8", "Nullable": true },
                { "Id": 5, "Name": "Int16", "Type": "Int16", "Nullable": true },
                { "Id": 6, "Name": "UInt16", "Type": "UInt16", "Nullable": true },
                { "Id": 7, "Name": "Int32", "Type": "Int32", "Nullable": true },
                { "Id": 8, "Name": "UInt32", "Type": "UInt32", "Nullable": true },
                { "Id": 9, "Name": "Int64", "Type": "Int64", "Nullable": true },
                { "Id": 10, "Name": "UInt64", "Type": "UInt64", "Nullable": true },
                { "Id": 11, "Name": "Float32", "Type": "Float32", "Nullable": true },
                { "Id": 12, "Name": "Float64", "Type": "Float64", "Nullable": true },
                { "Id": 13, "Name": "Decimal", "Type": "Decimal", "Nullable": true },
                { "Id": 14, "Name": "Guid", "Type": "Guid", "Nullable": true },
                { "Id": 15, "Name": "DateTimeOffset", "Type": "DateTimeOffset", "Nullable": true },
                { "Id": 16, "Name": "DateOnly", "Type": "DateOnly", "Nullable": true },
                { "Id": 17, "Name": "TimeOnly", "Type": "TimeOnly", "Nullable": true },
                { "Id": 18, "Name": "TimeSpan", "Type": "TimeSpan", "Nullable": true },
                { "Id": 19, "Name": "Level", "Type": "Enum", "Enum": "Level", "Nullable": true },
                { "Id": 20, "Name": "Wide", "Type": "Enum", "Enum": "Wide", "Nullable": true },
                { "Id": 21, "Name": "Exact", "Type": "String", "Nullable": true },
                { "Id": 22, "Name": "Folded", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 23, "Name": "Region", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase", "StringStorage": "Dictionary" },
                { "Id": 24, "Name": "Depot", "Type": "Reference", "EntityType": "Depot", "Nullable": true },
                { "Id": 25, "Name": "Owner", "Type": "Reference", "EntityType": "Owner", "Nullable": true },
                { "Id": 26, "Name": "Home", "Type": "Owned", "OwnedType": "Home", "Nullable": true },
                { "Id": 27, "Name": "Count", "Type": "Int32" },
                { "Id": 28, "Name": "Label", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ {{string.Join(", ", Indexes.Select(Declared))}} ]
            },
            {
              "Id": 2, "Name": "Depot",
              "Fields": [ { "Id": 1, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase" }, { "Id": 2, "Name": "Number", "Type": "Int32" } ],
              "PrimaryKey": [1, 2]
            },
            { "Id": 3, "Name": "Owner", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] }
          ]
        }
        """);

    private static string Declared(EveryIndex index, int place) =>
        $$"""{ "Id": {{place + 1}}, "Name": "{{index.Name}}", "Fields": [ {{string.Join(", ", index.Fields.Select(field => field.Path))}} ]{{(index.Unique ? ", \"Unique\": true" : "")}} }""";
}
