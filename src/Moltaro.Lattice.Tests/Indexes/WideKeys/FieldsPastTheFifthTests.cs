using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// A key as wide as its index tells every type apart in every place, also past the four fields Equal takes. Here the type is
// in the sixth of seven: entities that differ in that field alone, one group for each value of its pool and one for a null,
// are told apart by a value, by a set there or before it, and by a range there or after it.
public sealed class FieldsPastTheFifthTests
{
    private const int Sixth = 5;

    [Theory]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task Entities_that_differ_only_in_the_sixth_field_of_an_index_are_told_apart_by_it(string encoding)
    {
        var random = new Random(Sixth);
        EveryIndex[] indexes = [.. EveryField.All.Select(IndexWithSixth)];
        EveryRow[] rows = [.. indexes.SelectMany(ValuesOfRows).Select((values, place) => EveryRow.Of((long)place, values))];
        await using var database = await TestDatabases.OpenMasterAsync(EverySchema.Compile<long>("Int64", encoding, indexes));

        foreach (var row in rows)
        {
            await database.Set<EveryEntity<long>>().InsertAsync(row.ToEntity<long>());
        }

        foreach (var search in indexes.SelectMany(Searches))
        {
            EveryAnswer.Expect<long>(database, encoding, rows, search, random);
        }
    }

    private static EveryIndex IndexWithSixth(EveryField field)
    {
        EveryField[] others = [.. EveryField.All.Where(other => other.Name != field.Name).Take(6)];

        return new EveryIndex($"Past{field.Name.Replace(".", "", StringComparison.Ordinal)}", [.. others[..Sixth], field, others[Sixth]], Unique: false);
    }

    // Three rows for each value of the sixth field, two of them with one value in the seventh; every other field has the
    // first value of its pool.
    private static IEnumerable<Dictionary<string, object?>> ValuesOfRows(EveryIndex index)
    {
        var last = index.Fields[Sixth + 1];

        foreach (var value in ValuesOf(index.Fields[Sixth]))
        {
            foreach (var place in new[] { 0, 1, 0 })
            {
                yield return EveryField.All.ToDictionary(
                    field => field.Name,
                    field => field.Name == index.Fields[Sixth].Name ? value : field.Pool[field.Name == last.Name ? place : 0]);
            }
        }
    }

    private static object?[] ValuesOf(EveryField field) => field.Nullable ? [.. field.Pool, null] : [.. field.Pool];

    private static IEnumerable<EverySearch> Searches(EveryIndex index)
    {
        object?[] before = [.. index.Fields.Take(Sixth).Select(field => field.Pool[0])];
        var values = ValuesOf(index.Fields[Sixth]);
        var last = index.Fields[Sixth + 1].Pool;

        foreach (var value in values)
        {
            yield return new EverySearch(index, [.. before, value], null, [], null, null);
            yield return new EverySearch(index, [.. before, value, last[0]], null, [], null, null);
        }

        // A set there, of all the values and of every other one, with a value after it and without.
        yield return new EverySearch(index, before, [.. Enumerable.Reverse(values), values[0]], [], null, null);
        yield return new EverySearch(index, before, values, [last[1]], null, null);
        yield return new EverySearch(index, before, [.. values.Where((_, place) => place % 2 == 1)], [], null, null);

        // A set in the first place and in the fourth, the first of those the key holds in an array.
        foreach (var place in new[] { 0, 3 })
        {
            object?[] set = [null, index.Fields[place].Pool[1], before[place]];

            yield return new EverySearch(index, before[..place], set, [.. before[(place + 1)..], values[^1]], null, null);
            yield return new EverySearch(index, before[..place], set, [.. before[(place + 1)..], values[0], last[0]], null, null);
        }

        // A range there, open at either end, and one after it, behind a value and behind a set.
        yield return new EverySearch(index, before, null, [], RangeEnd.Including(values[0]!), null);
        yield return new EverySearch(index, before, null, [], null, RangeEnd.Excluding(values[1]!));
        yield return new EverySearch(index, [.. before, values[1]], null, [], null, RangeEnd.Including(last[0]));
        yield return new EverySearch(index, before, values, [], RangeEnd.Excluding(last[0]), null);
    }
}
