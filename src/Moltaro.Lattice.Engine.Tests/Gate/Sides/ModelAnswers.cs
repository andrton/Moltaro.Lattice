using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// How many entities a read finds in the state of a RecordModel, computed from its live records and
// independent of every side: a read by identifier or through a view finds the root of its key; an exact
// lookup every root whose indexed fields hold its values; a range read, up to its Limit, every root whose
// leading field holds its First and whose next field is at least its From. Text compares ordinally, a
// compound key by its parts in order: the comparers the schema declares.
internal sealed class ModelAnswers
{
    private readonly RecordModel _model;

    private readonly Dictionary<(string EntityType, string Index, string First, string? Second), int> _exact = [];

    // The ordered values of the field a range read bounds, by entity type, index and the value of the
    // leading field ("" for an index whose range starts at its first field).
    private readonly Dictionary<(string EntityType, string Index, string First), List<string>> _ordered = [];

    public ModelAnswers(RecordModel model)
    {
        _model = model;

        foreach (var user in model.Live("User"))
        {
            Count("User", "ByLogin", Text(user["Login"]), null);
            Count("User", "ByEmail", Text(user["Email"]), null);
            Count("User", "ByRegionAndLogin", Text(user["Region"]), Text(user["Login"]));
            Order("User", "ByRegionAndLogin", Text(user["Region"]), Text(user["Login"]));
        }

        foreach (var group in model.Live("Group"))
        {
            Count("Group", "ByName", Text(group["Name"]), null);
            Order("Group", "ByName", "", Text(group["Name"]));
        }

        foreach (var role in model.Live("Role"))
        {
            Count("Role", "ByName", Text(role["Name"]), null);
            Order("Role", "ByName", "", Text(role["Name"]));
        }

        foreach (var setting in model.Live("Setting"))
        {
            Count("Setting", "BySectionAndName", Text(setting["Section"]), Text(setting["Name"]));
            Order("Setting", "BySectionAndName", Text(setting["Section"]), Text(setting["Name"]));
        }

        foreach (var values in _ordered.Values)
        {
            values.Sort(StringComparer.Ordinal);
        }
    }

    // How many entities the read finds in the model.
    public int Count(ReadRequest read) => read.Class switch
    {
        ReadClassEnum.Identifier or ReadClassEnum.View => _model.Find(read.EntityType, read.Identifier!) is null ? 0 : 1,
        ReadClassEnum.ExactIndex => _exact.GetValueOrDefault((read.EntityType, read.Index!, read.First!, read.Second)),
        _ => Math.Min(read.Limit!.Value, InRange(read)),
    };

    private int InRange(ReadRequest read)
    {
        if (!_ordered.TryGetValue((read.EntityType, read.Index!, read.First ?? ""), out var values))
        {
            return 0;
        }

        if (read.From is null)
        {
            return values.Count;
        }

        // The first value at least From, by a binary search of the ordinal order.
        var low = 0;
        var high = values.Count;

        while (low < high)
        {
            var middle = (low + high) / 2;

            if (string.CompareOrdinal(values[middle], read.From) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return values.Count - low;
    }

    private void Count(string entityType, string index, string first, string? second)
    {
        var key = (entityType, index, first, second);
        _exact[key] = _exact.GetValueOrDefault(key) + 1;
    }

    private void Order(string entityType, string index, string first, string value)
    {
        if (!_ordered.TryGetValue((entityType, index, first), out var values))
        {
            values = [];
            _ordered.Add((entityType, index, first), values);
        }

        values.Add(value);
    }

    private static string Text(object? value) => (string)value!;
}
