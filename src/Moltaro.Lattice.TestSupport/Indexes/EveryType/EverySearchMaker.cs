namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// Makes random searches by the key of an entity, one of its values in a set of others most of the time, so that most have
// matches. The values of a field are those the entities choose from.
internal sealed class EverySearchMaker(Random random, Func<EveryField, object[]> valuesOf)
{
    public static EverySearch Whole(EveryIndex index) => new(index, [], null, [], null, null);

    // By the values of the key in the first fields of the index, as many as the count, with a range after them or none; now and
    // then by the beginning of the last of them, when it is a text.
    public EverySearch Around(EveryIndex index, IReadOnlyList<object?> key, int count)
    {
        var beginning = BeginningsAndCounts.AreBuilt && random.Next(3) == 0 ? BeginningOf(index.Fields[count - 1], key[count - 1]) : null;
        count -= beginning is null ? 0 : 1;

        object?[] values = [.. key.Take(count)];
        var hasSet = count > 0 && random.Next(5) != 0;
        var place = hasSet ? random.Next(count) : count;
        var ranged = beginning is null && count < index.Fields.Count && random.Next(5) < 2;

        return new EverySearch(
            index,
            values[..place],
            hasSet ? SetWith(index.Fields[place], values[place]) : null,
            hasSet ? values[(place + 1)..] : [],
            ranged ? End(index.Fields[count], isNeeded: false) : null,
            ranged ? End(index.Fields[count], isNeeded: true) : null,
            beginning);
    }

    // The first characters of the text, none or all of them as well, or of another text of the field; null when the field
    // holds no texts.
    private string? BeginningOf(EveryField field, object? value)
    {
        if (field.Pool[0] is not string)
        {
            return null;
        }

        var text = value is string held && random.Next(4) != 0 ? held : (string)OneOf(field.Pool);
        var length = random.Next(4) == 0 ? text.Length : random.Next(text.Length + 1);
        var endsInside = length > 0 && length < text.Length && char.IsSurrogatePair(text[length - 1], text[length]);

        return text[..(endsInside ? length + 1 : length)];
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
