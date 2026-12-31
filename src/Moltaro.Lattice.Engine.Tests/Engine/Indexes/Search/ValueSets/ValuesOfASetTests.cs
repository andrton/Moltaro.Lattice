using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets;

// A search takes the values of its set in the order of the index and none of them twice, whatever order they are given in
// (docs/design/ordered-index.md, "A set of values", 1). For a field of every type an index can hold, with the ends of the
// type and a null among the values, and equal ones in different spellings (EveryField).
public sealed class ValuesOfASetTests
{
    [Theory]
    [InlineData("ascending")]
    [InlineData("ascending but for the last")]
    [InlineData("ascending, each twice")]
    [InlineData("descending")]
    [InlineData("all equal")]
    public async Task Values_given_in_any_order_are_taken_in_the_order_of_the_index_and_none_twice(string given)
    {
        var random = new Random(1);
        EveryIndex[] indexes = [.. EveryField.All.Select((field, place) => new EveryIndex($"By{place}", [field], Unique: false))];
        EveryRow[] rows = [.. Enumerable.Range(0, EveryField.All.Max(field => field.Pool.Length) + 1).Select(RowOf)];
        await using var database = await EngineMaster.OpenAsync(EverySchema.Compile<long>("Int64", "Utf8", indexes));
        var entities = database.Set<EveryEntity<long>>();

        foreach (var row in rows)
        {
            await entities.InsertAsync(row.ToEntity<long>());
        }

        foreach (var (place, index) in indexes.Index())
        {
            var byField = entities.Index(index.Name);
            List<long> whole = [.. byField.Find(IndexKey.All).Select(entity => entity.Id)];

            foreach (var set in SetsOf(given, index))
            {
                var search = new EverySearch(index, [], set, [], null, null);
                var key = search.Key(random);
                var taken = IndexKeys.Of(database.Parts!.Tables.Stored(1).Indexes[place].Layout, key).Count;
                var found = byField.Find(key).Select(entity => entity.Id);
                var expected = whole.Where(id => search.Matches(rows[id]));

                Assert.True(taken == search.Distinct().Count, $"{search} takes {taken} values, not {search.Distinct().Count}.");
                Assert.True(expected.SequenceEqual(found), $"{search} finds [{string.Join(", ", found)}], and the index has them as [{string.Join(", ", expected)}].");
            }
        }
    }

    // A row has the value at its place in every pool, from the start again in a shorter one, and the last row has none.
    private static EveryRow RowOf(int id) => EveryRow.Of((long)id, EveryField.All.ToDictionary(
        field => field.Name,
        field => field.Nullable && id == EveryField.All.Max(other => other.Pool.Length) ? null : field.Pool[id % field.Pool.Length]));

    private static IEnumerable<object?[]> SetsOf(string given, EveryIndex index)
    {
        var field = index.Fields[0];
        object?[] values = field.Nullable ? [.. field.Pool, null] : [.. field.Pool];
        object?[] ascending = [.. new EverySearch(index, [], values, [], null, null).Distinct()];

        return given switch
        {
            "ascending" => [ascending],
            "ascending but for the last" => [[.. ascending[1..], ascending[0]]],
            "ascending, each twice" => [[.. ascending.SelectMany(value => new[] { value, value })]],
            "descending" => [[.. Enumerable.Reverse(ascending)]],
            _ => [.. ascending.Select(value => new[] { value, value, value })],
        };
    }
}
