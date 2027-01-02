using System.Runtime.CompilerServices;
using Moltaro.Lattice.TestSupport.Text;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Indexes;

// The model of a search of an index: the stored entities in a plain list, ordered and matched by the rules of the order
// alone, never by the engine (docs/design/ordered-index.md, "Entries and their order", "How a range is walked" and "A set
// of values"). Entities of one key come in no order the contract states, so an answer is held as its sequence of keys and
// the set of its ids. An entity has one entry for each of its keys, several of one id in an index over the members of a
// collection. IndexModelTests holds the model itself against answers written out.
internal sealed class IndexModel
{
    private readonly IReadOnlyList<IComparer<object>> _parts;

    // A model of an index of the parts given, each by its order. An entry may hold more values than the
    // index has parts; the model reads only the first of them.
    public IndexModel(params IReadOnlyList<IComparer<object>> parts)
    {
        _parts = parts;
    }

    // CompareTo of the .NET type of the value: a NaN first and the two zeros equal, a Decimal whatever its scale, a
    // DateTimeOffset by its instant (docs/decisions/queries.md, Q07.3.6). A text by its UTF-16 code units.
    public static IComparer<object> ByValue { get; } = Comparer<object>.Create(static (left, right) =>
        left is string text ? Math.Sign(string.CompareOrdinal(text, (string)right)) : Math.Sign(Comparer<object>.Default.Compare(left, right)));

    public static IComparer<object> Ordinal { get; } = Comparer<object>.Create(static (left, right) =>
        Math.Sign(string.CompareOrdinal((string)left, (string)right)));

    // By the code units of the simple uppercase mapping (CaseRule; the decision on strings, Q46).
    public static IComparer<object> WithoutCase { get; } = Comparer<object>.Create(static (left, right) =>
        string.Equals((string)left, (string)right, StringComparison.Ordinal) ? 0 : Math.Sign(string.CompareOrdinal(UppercaseOf((string)left), UppercaseOf((string)right))));

    // The simple uppercase mapping of each text compared without case, kept for as long as the text lives: a
    // text of the model is compared many times, and its mapping costs its length. Texts of the same spelling
    // need no mapping.
    private static ConditionalWeakTable<string, string> Uppercase { get; } = [];

    public int Parts => _parts.Count;

    // The value as a read returns it: a DateTimeOffset at the offset zero, its instant kept
    // (docs/decisions/schema-and-types.md, "UTC instant, no retained input offset"); every other value as
    // it was given, the bits of a floating-point value and the scale of a Decimal included.
    public static object? AsRead(object? value) =>
        value is DateTimeOffset moment ? new DateTimeOffset(moment.UtcTicks, TimeSpan.Zero) : value;

    // The order of two values by the order given: below zero when the first comes first. A null comes after every value and
    // equals another null.
    public static int Compare(IComparer<object> order, object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null == right is null ? 0 : left is null ? 1 : -1;
        }

        return Math.Sign(order.Compare(left, right));
    }

    // The order of two values of a part.
    public int ComparePart(int part, object? left, object? right) => Compare(_parts[part], left, right);

    // The order of two keys, over the first parts given or every part of the index.
    public int CompareKeys(IReadOnlyList<object?> left, IReadOnlyList<object?> right, int? parts = null)
    {
        for (var part = 0; part < (parts ?? Parts); part++)
        {
            var order = ComparePart(part, left[part], right[part]);

            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }

    // Whether an entity with the key matches the search: each leading part equals the value given or one of the set, a null
    // a null, and the next part lies in the range or begins with the text given, which no null does.
    public bool Matches(ModelSearch search, IReadOnlyList<object?> key)
    {
        for (var part = 0; part < search.Leading.Count; part++)
        {
            var matches = search.Leading[part] is ModelSet set
                ? set.Values.Any(value => ComparePart(part, value, key[part]) == 0)
                : ComparePart(part, search.Leading[part], key[part]) == 0;

            if (!matches)
            {
                return false;
            }
        }

        var next = search.Leading.Count;

        return search.Beginning is { } beginning
            ? BeginsWith(next, key[next], beginning)
            : !search.HasRange || InRange(next, key[next], search.From, search.To);
    }

    // The answer of the search over the entries: its matches in the order of the index, or in the exact reverse of it, an
    // entity of several only at the first of them in that direction.
    public List<ModelEntry> Answer(IEnumerable<ModelEntry> entries, ModelSearch search)
    {
        var matches = entries.Where(entry => Matches(search, entry.Key)).ToList();

        matches.Sort((left, right) => CompareKeys(left.Key, right.Key));

        if (search.Reverse)
        {
            matches.Reverse();
        }

        return [.. matches.DistinctBy(entry => entry.Id)];
    }

    // That the answer is the one of the model: the same keys in the same order, and the same ids.
    public void Expect(string search, IReadOnlyList<ModelEntry> expected, IReadOnlyList<ModelEntry> actual)
    {
        for (var place = 0; place < Math.Min(expected.Count, actual.Count); place++)
        {
            Check(
                CompareKeys(expected[place].Key, actual[place].Key) == 0,
                () => $"{search} returned {actual[place]} at {place}, where the model has the key of {expected[place]}.{Environment.NewLine}{Listing(actual)}");
        }

        Check(
            expected.Count == actual.Count,
            () => $"{search} returned {actual.Count} entities, not the {expected.Count} of the model; the first place it leaves the model is {Math.Min(expected.Count, actual.Count)}.{Environment.NewLine}{Listing(actual)}");

        ExpectIds(search, expected, actual);
    }

    // That a page of the answer, after Offset of its matches and at most Limit of them, is the one of the
    // model as far as the contract states it: the keys at every place of the page in their order; no entity
    // twice; every entity a match whose key is the key at its place. The entities of one key come in no
    // order the contract states, so when the page cuts a run of equal keys at either end, which entities of
    // that run it holds is not stated; a page that cuts no run holds the entities of the model.
    public void ExpectPage(string search, IReadOnlyList<ModelEntry> all, int offset, int? limit, IReadOnlyList<ModelEntry> actual)
    {
        var start = Math.Min(offset, all.Count);
        var end = limit is { } most ? Math.Min(all.Count, start + most) : all.Count;
        var expected = all.Skip(start).Take(end - start).ToList();

        Check(
            expected.Count == actual.Count,
            () => $"{search} after {offset} with a limit of {limit} returned {actual.Count} entities, not the {expected.Count} of the model.{Environment.NewLine}{Listing(actual)}");
        Check(actual.Count == actual.Select(entry => entry.Id).Distinct().Count(), () => $"{search} after {offset} returned an entity twice.{Environment.NewLine}{Listing(actual)}");

        for (var place = 0; place < expected.Count; place++)
        {
            var entry = actual[place];
            var match = all.SingleOrDefault(candidate => candidate.Id == entry.Id);

            Check(
                CompareKeys(expected[place].Key, entry.Key) == 0 && match is not null && CompareKeys(match.Key, entry.Key) == 0,
                () => $"{search} after {offset} returned {entry} at {place}, where the model has a match with the key of {expected[place]}.{Environment.NewLine}{Listing(actual)}");
        }

        var cutsRun = (start > 0 && start < all.Count && CompareKeys(all[start - 1].Key, all[start].Key) == 0)
            || (end > start && end < all.Count && CompareKeys(all[end - 1].Key, all[end].Key) == 0);

        if (!cutsRun)
        {
            ExpectIds($"{search} after {offset}", expected, actual);
        }
    }

    // That each entity of the answer holds the values it was stored with, bit for bit, as the expected
    // entities hold them: the scale of a Decimal, the sign of a zero and the payload of a NaN included.
    public static void ExpectStored(string search, IReadOnlyList<ModelEntry> expected, IReadOnlyList<ModelEntry> actual)
    {
        var byId = expected.ToDictionary(entry => entry.Id);

        foreach (var entry in actual)
        {
            var stored = byId[entry.Id];

            for (var part = 0; part < stored.Key.Count; part++)
            {
                Check(Equals(BitsOf(stored.Key[part]), BitsOf(entry.Key[part])), () => $"{search} returned {entry}, which was stored as {stored}.");
            }
        }
    }

    // That the condition holds, with the message of the failure made only when it does not: a message lists
    // the answer, and a search is checked at every place of it.
    public static void Check(bool holds, Func<string> failure)
    {
        if (!holds)
        {
            Assert.Fail(failure());
        }
    }

    // That the answer holds the ids of the model, as a set, since entities of one key come in no order.
    private static void ExpectIds(string search, IReadOnlyList<ModelEntry> expected, IReadOnlyList<ModelEntry> actual)
    {
        var expectedIds = expected.Select(entry => entry.Id).Order().ToList();
        var actualIds = actual.Select(entry => entry.Id).Order().ToList();

        Check(expectedIds.SequenceEqual(actualIds), () =>
        {
            var place = Enumerable.Range(0, Math.Min(expectedIds.Count, actualIds.Count)).FirstOrDefault(at => expectedIds[at] != actualIds[at], Math.Min(expectedIds.Count, actualIds.Count));
            var found = place < actualIds.Count ? $"the id {actualIds[place]}" : "no more ids";
            var model = place < expectedIds.Count ? $"the id {expectedIds[place]}" : "no more ids";

            return $"{search} returned the ids of other entities than the model: in ascending order, at {place}, {found} where the model has {model}.{Environment.NewLine}{Listing(actual)}";
        });
    }

    // Whether the first characters of the text, as many as the beginning has, are equal to it by the rule of the part. No case
    // mapping changes the number of code units of a character (CaseRule), so they have as many units as the beginning, unless
    // that many would end inside a character, which then is none of them.
    private bool BeginsWith(int part, object? value, string beginning)
    {
        if (value is not string text || text.Length < beginning.Length)
        {
            return false;
        }

        var length = beginning.Length;
        var endsInside = length > 0 && length < text.Length && char.IsSurrogatePair(text[length - 1], text[length]);

        return !endsInside && ComparePart(part, text[..length], beginning) == 0;
    }

    private bool InRange(int part, object? value, RangeEnd? from, RangeEnd? to)
    {
        if (value is null)
        {
            return false;
        }

        if (from is not null)
        {
            var side = ComparePart(part, value, from.Value);

            if (side < 0 || (side == 0 && !from.Inclusive))
            {
                return false;
            }
        }

        if (to is not null)
        {
            var side = ComparePart(part, value, to.Value);

            if (side > 0 || (side == 0 && !to.Inclusive))
            {
                return false;
            }
        }

        return true;
    }

    // A value with the bits that tell values of one key apart: the scale of a Decimal, the sign of a zero
    // and the payload of a NaN.
    private static object? BitsOf(object? value) => value switch
    {
        decimal number => string.Join(",", decimal.GetBits(number)),
        double number => BitConverter.DoubleToInt64Bits(number),
        float number => BitConverter.SingleToInt32Bits(number),
        _ => value,
    };

    private static string UppercaseOf(string text) => Uppercase.GetValue(text, CaseRule.ToUpper);

    private static string Listing(IEnumerable<ModelEntry> entries)
    {
        var shown = entries.Take(40).Select(entry => entry.ToString()).ToList();

        return string.Join(Environment.NewLine, shown);
    }
}
