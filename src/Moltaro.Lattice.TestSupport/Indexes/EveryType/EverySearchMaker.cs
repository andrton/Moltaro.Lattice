namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// Makes random searches by the key of an entity, one of its values in a set of others most of the time, so that most have
// matches. The values of a field are those the entities choose from.
internal sealed class EverySearchMaker(Random random, Func<EveryField, object[]> valuesOf)
{
    public static EverySearch Whole(EveryIndex index) => new(index, [], null, [], null, null);

    // By the values of the key in the first fields of the index, as many as the count, with a range after them or none.
    public EverySearch Around(EveryIndex index, IReadOnlyList<object?> key, int count)
    {
        object?[] values = [.. key.Take(count)];
        var hasSet = random.Next(5) != 0;
        var place = hasSet ? random.Next(count) : count;
        var ranged = count < index.Fields.Count && random.Next(5) < 2;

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
        if (random.Next(25) == 0)
        {
            return [];
        }

        var set = new List<object?>();

        if (random.Next(8) != 0)
        {
            set.Add(value);
        }

        for (var more = random.Next(6); more >= 0; more--)
        {
            set.Add(random.Next(4) switch
            {
                0 => field.Pool[random.Next(field.Pool.Length)],
                1 when field.Nullable => null,
                _ => OneOf(valuesOf(field)),
            });
        }

        var values = set.ToArray();
        random.Shuffle(values);

        return values;
    }

    private object OneOf(object[] values) => values[random.Next(values.Length)];

    // The upper end is there always, the lower one half of the time.
    private RangeEnd? End(EveryField field, bool isNeeded) =>
        isNeeded || random.Next(2) == 0 ? new RangeEnd(OneOf(field.Pool), Inclusive: random.Next(2) == 0) : null;
}
