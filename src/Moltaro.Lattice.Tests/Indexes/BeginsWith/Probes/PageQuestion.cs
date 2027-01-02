namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A key for an index over pages: values for its first parts, several of them at the place of a set, then the beginning of a
// text, a range or nothing. What it finds follows from the letters of the texts alone (Spelling).
internal sealed record PageQuestion(PageIndex Index, object?[][] Leading, int SetPlace, Spelling? Beginning, PageRange? Range)
{
    private const int NoSet = -1;

    // Around a key that a page has, so that most questions find something: its own values, or some more of other pages too.
    public static PageQuestion Next(Random random, SpellingMaker maker, IReadOnlyList<Page> pages)
    {
        var index = PageSchema.Indexes[random.Next(PageSchema.Indexes.Count)];
        List<object?[]> keys = [.. Enumerable.Range(0, 4).SelectMany(_ => index.KeysOf(pages[random.Next(pages.Count)]))];

        if (keys.Count == 0)
        {
            return new PageQuestion(index, [], NoSet, null, null);
        }

        var key = keys[random.Next(keys.Count)];
        int[] texts = [.. Enumerable.Range(0, index.Parts.Length).Where(place => index.Parts[place].IsText)];
        var asksForABeginning = random.Next(10) < 6;
        var count = asksForABeginning ? texts[random.Next(texts.Length)] : random.Next(index.Parts.Length + 1);
        var set = count > 0 && random.Next(3) == 0 ? random.Next(count) : NoSet;
        object?[][] leading = [.. Enumerable.Range(0, count).Select(place => place == set ? SetOf(place) : new object?[] { Spelled(place, key[place]) })];

        if (asksForABeginning)
        {
            return new PageQuestion(index, leading, set, maker.BeginningOf(key[count] as Spelling ?? maker.Stem()), null);
        }

        return count < index.Parts.Length && random.Next(2) == 0
            ? new PageQuestion(index, leading, set, null, RangeAt(count))
            : new PageQuestion(index, leading, set, null, null);

        // Values of several pages, one of them twice at times, in any order.
        object?[] SetOf(int place)
        {
            object?[] values = [.. Enumerable.Range(0, random.Next(6)).Select(_ => Spelled(place, keys[random.Next(keys.Count)][place])), Spelled(place, key[place])];
            random.Shuffle(values);

            return values;
        }

        object? Spelled(int place, object? value) =>
            value is Spelling text && index.Parts[place].IgnoresCase && random.Next(2) == 0 ? maker.Respelled(text) : value;

        PageRange? RangeAt(int place)
        {
            object[] ends = [.. Enumerable.Range(0, 2).Select(_ => keys[random.Next(keys.Count)][place]).OfType<object>().Order(Comparer<object>.Create(index.Parts[place].Compare))];

            return ends.Length == 0 ? null : random.Next(3) switch
            {
                0 => new PageRange(ends[0], random.Next(2) == 0, null, false),
                1 => new PageRange(null, false, ends[^1], random.Next(2) == 0),
                _ => new PageRange(ends[0], random.Next(2) == 0, ends[^1], random.Next(2) == 0),
            };
        }
    }

    public IndexKey Key()
    {
        var key = IndexKey.All;

        for (var place = 0; place < Leading.Length; place++)
        {
            object?[] values = [.. Leading[place].Select(Given)];

            key = place == SetPlace ? key.ThenIn<object?>(values) : key.ThenEqual(values[0]);
        }

        if (Beginning is not null)
        {
            return key.ThenStartsWith(Beginning.Text);
        }

        return Range is null ? key : key.Range(BoundOf(Range.From, Range.IncludesFrom), BoundOf(Range.To, Range.IncludesTo));
    }

    public bool Matches(object?[] key)
    {
        for (var place = 0; place < Leading.Length; place++)
        {
            if (!HasValue(place, key[place]))
            {
                return false;
            }
        }

        if (Beginning is null && Range is null)
        {
            return true;
        }

        var part = Index.Parts[Leading.Length];

        if (key[Leading.Length] is not { } value)
        {
            return false;
        }

        if (Beginning is not null)
        {
            return ((Spelling)value).BeginsWith(Beginning, part.IgnoresCase);
        }

        return (Range!.From is null || IsWithin(part.Compare(Range.From, value), Range.IncludesFrom))
            && (Range.To is null || IsWithin(part.Compare(value, Range.To), Range.IncludesTo));
    }

    public override string ToString()
    {
        var leading = Leading.Select((values, place) => place == SetPlace ? $"one of [{string.Join(", ", values.Select(Shown))}]" : Shown(values[0]));
        var end = Beginning is not null ? $"begins with {Beginning}"
            : Range is null ? "anything"
            : $"from {Shown(Range.From)}{(Range.IncludesFrom ? "" : ", not itself,")} to {Shown(Range.To)}{(Range.IncludesTo ? "" : ", not itself")}";

        return $"{Index.Name}: ({string.Join("; ", leading.Append(end))})";
    }

    private static bool IsWithin(int order, bool isIncluded) => order < 0 || (order == 0 && isIncluded);

    private bool HasValue(int place, object? value) => Leading[place].Any(wanted => Index.Parts[place].Compare(wanted, value) == 0);

    private static string Shown(object? value) => value?.ToString() ?? "null";

    private static object? Given(object? value) => value is Spelling text ? text.Text : value;

    private static IndexBound? BoundOf(object? value, bool isIncluded) =>
        value is null ? null : isIncluded ? IndexBound.Inclusive(Given(value)!) : IndexBound.Exclusive(Given(value)!);
}
