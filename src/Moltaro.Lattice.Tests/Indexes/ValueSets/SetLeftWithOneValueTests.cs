using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// A set in which one value is left, however often it was given, is the search of that value
// (docs/design/ordered-index.md, "A set of values"): the same entities in every form of Find and under writes, and the
// same memory.
public sealed class SetLeftWithOneValueTests
{
    private static readonly EveryField Number = EveryField.All.Single(field => field.Name == "Count");

    // Every type an index can hold, through a class and by name, in both directions and in pages; Number is the id, so the
    // index of a field and Number is unique.
    [Fact]
    public async Task Value_or_null_given_twice_finds_what_it_finds_once_alone_before_a_field_and_before_a_range()
    {
        var random = new Random(1);
        EveryIndex[] indexes = [.. EveryField.All.Where(field => field != Number).Select((field, place) => new EveryIndex($"By{place}", [field, Number], Unique: true))];
        EveryRow[] rows = [.. Enumerable.Range(0, 3 * (EveryField.All.Max(field => field.Pool.Length) + 1)).Select(RowOf)];
        await using var database = await OpenWithAsync(indexes, rows);

        foreach (var index in indexes)
        {
            foreach (var value in ValuesOf(index.Fields[0]))
            {
                object?[] twice = [value, value];
                var alone = new EverySearch(index, [], twice, [], null, null);
                var last = rows.LastOrDefault(alone.Matches)?[Number] ?? -1;

                EverySearch[] searches =
                [
                    alone,
                    new(index, [], twice, [last], null, null),
                    new(index, [], twice, [-1], null, null),
                    new(index, [], twice, [], RangeEnd.Including(rows.Length / 3), RangeEnd.Excluding(last)),
                ];

                foreach (var search in searches)
                {
                    EveryAnswer.Expect<long>(database, "a value twice", rows, search, random);
                }

                EveryAnswer.Expect<long>(database, "a condition of a value twice", rows, new EverySearch(indexes[0], [], null, [], null, null), random, alone);
            }
        }
    }

    // A key of more than four values keeps the fourth and those after it in an array of its own.
    [Fact]
    public async Task Value_given_twice_in_any_place_of_a_wide_key_finds_what_it_finds_once()
    {
        var random = new Random(2);
        string[] fields = ["Boolean", "Level", "Folded", "Int64", "Depot", "Decimal"];
        var index = new EveryIndex("ByMany", [.. fields.Select(name => EveryField.All.Single(field => field.Name == name)), Number], Unique: false);
        EveryRow[] rows = [.. Enumerable.Range(0, 12).Select(RowOf)];
        await using var database = await OpenWithAsync([index], rows);

        foreach (var row in rows)
        {
            var key = index.KeyOf(row);

            for (var place = 0; place < fields.Length; place++)
            {
                object?[] twice = [key[place], key[place]];
                var whole = new EverySearch(index, key[..place], twice, key[(place + 1)..], null, null);
                var ranged = new EverySearch(index, key[..place], twice, key[(place + 1)..^1], RangeEnd.Including(0), null);

                EveryAnswer.Expect<long>(database, "a wide key", rows, whole, random);
                EveryAnswer.Expect<long>(database, "a wide key", rows, ranged, random);
            }
        }
    }

    [Fact]
    public async Task Writes_between_the_steps_change_a_search_by_a_value_and_by_that_value_twice_alike()
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8",
        [
            WalkRows.Of(1, a: 1, b: "a"), WalkRows.Of(2, a: 1, b: "b"), WalkRows.Of(3, a: 1, b: "c"), WalkRows.Of(4, a: 1, b: "d"),
            WalkRows.Of(5, a: 1, b: "e"), WalkRows.Of(6, a: 1, b: "f"), WalkRows.Of(7, a: 2, b: "a"),
        ]);
        var rows = database.Set<Row>();
        var byClass = rows.Index("ByAB");
        var byName = database.Set("Row").Index("ByAB");
        IEnumerator<ModelEntry>[] searches =
        [
            .. new[] { IndexKey.Equal<int?>(1), IndexKey.In<int?>([1, 1, 1]) }.SelectMany(key => new[]
            {
                byClass.Find(key).Select(SetSearch.EntryOf).GetEnumerator(),
                byName.Find(key).Select(SetSearch.EntryOf).GetEnumerator(),
            }),
        ];

        ExpectNext(1, "a");

        // Returned and ahead of the search again; gone; changed where it is; moved to another value; and stored anew.
        await rows.ReplaceAsync(WalkRows.Of(1, a: 1, b: "y"));
        await rows.DeleteAsync(2L);
        await rows.ReplaceAsync(WalkRows.Of(3, a: 1, b: "c", d: "changed"));
        await rows.ReplaceAsync(WalkRows.Of(4, a: 2, b: "d"));
        await rows.DeleteAsync(5L);
        await rows.InsertAsync(WalkRows.Of(5, a: 1, b: "e", d: "anew"));

        ExpectNext(3, "c", "changed");
        ExpectNext(5, "e", "anew");

        // Moved in from another value, ahead of the search and behind it.
        await rows.ReplaceAsync(WalkRows.Of(7, a: 1, b: "z"));
        await rows.ReplaceAsync(WalkRows.Of(4, a: 1, b: "b"));

        ExpectNext(6, "f");
        ExpectNext(7, "z");
        Assert.All(searches, steps => Assert.False(steps.MoveNext()));

        void ExpectNext(long id, string b, string? d = null)
        {
            foreach (var steps in searches)
            {
                Assert.True(steps.MoveNext(), $"A search ended before the entity {id}.");
                Assert.Equal(id, steps.Current.Id);
                Assert.Equal([1, b, null, d], steps.Current.Key);
            }
        }
    }

    // A search that sees its end with the first entity it returns remembers nothing, so no limit is too small for it. The
    // second set is equal by the comparison of its field alone.
    [Fact]
    public async Task Value_given_twice_counts_nothing_against_the_memory_limit_where_the_value_counts_nothing()
    {
        await using var database = await WalkSchema.OpenAsync("Utf8", readMemoryLimit: 1);
        await database.Set<Row>().InsertAsync(WalkRows.Of(1, a: 1, b: "b", c: 2, d: "a"));
        var whole = database.Set<Row>().Index("ByABCD");
        var byName = database.Set("Row").Index("ByABCD");

        foreach (var key in new[]
        {
            IndexKey.Equal<int?, string?, long?, string?>(1, "b", 2, "A"),
            IndexKey.In<int?>([1, 1]).ThenEqual("b").ThenEqual<long?>(2).ThenEqual("a"),
            IndexKey.Equal<int?, string?, long?>(1, "b", 2).ThenIn(["a", "A"]),
        })
        {
            Assert.Equal(1L, Assert.Single(whole.Find(key)).Id);
            Assert.Equal(1L, Assert.Single(whole.Find(key, new LatticeFindOptions()).Items).Id);
            Assert.Equal(1L, Assert.Single(byName.Find(key)).Get<long>("Id"));
            Assert.Equal(1L, Assert.Single(byName.Find(key, new LatticeFindOptions { Reverse = true }).Items).Get<long>("Id"));
        }
    }

    // A row has one of the values of every field, in their order and from the start again after the last, and its id as Number.
    private static EveryRow RowOf(int id) => EveryRow.Of((long)id, EveryField.All.ToDictionary(
        field => field.Name,
        field => field == Number ? id : ValuesOf(field)[id % ValuesOf(field).Length]));

    private static object?[] ValuesOf(EveryField field) => field.Nullable ? [.. field.Pool, null] : [.. field.Pool];

    private static async Task<ILatticeDatabase> OpenWithAsync(EveryIndex[] indexes, EveryRow[] rows)
    {
        var database = await TestDatabases.OpenMasterAsync(EverySchema.Compile<long>("Int64", "Utf8", indexes));

        foreach (var row in rows)
        {
            await database.Set<EveryEntity<long>>().InsertAsync(row.ToEntity<long>());
        }

        return database;
    }
}
