using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// A search by a set of values returns the union of the searches by each value, each entity once, in the order of the
// index or its reverse, by name and through a class. The answers are those of the rows of GridRows by the rules of
// the order (SetSearch), never of another search.
public sealed class SetSearchTests
{
    public static IEnumerable<TheoryDataRow<int, bool>> PlacesAndDirections =>
        from place in Enumerable.Range(0, 4)
        from reverse in new[] { false, true }
        select new TheoryDataRow<int, bool>(place, reverse);

    [Theory]
    [MemberData(nameof(PlacesAndDirections))]
    public async Task Set_on_any_field_followed_by_values_and_by_a_range_finds_the_union_in_the_order_of_the_index(int place, bool reverse)
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8", GridRows.All);

        foreach (var search in SearchesAt(place))
        {
            Expect(database, search, GridRows.All, reverse);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_set_finds_nothing_and_a_set_of_one_value_finds_its_entities(bool reverse)
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8", GridRows.All);

        // An empty set finds nothing whatever stands beside it.
        Expect(database, new SetSearch(1, [], [], []), GridRows.All, reverse);
        Expect(database, new SetSearch(4, [], [], ["a"]), GridRows.All, reverse);
        Expect(database, new SetSearch(4, [1], [], [], RangeEnd.Including(1L)), GridRows.All, reverse);
        Assert.Empty(database.Set<Row>().Index("ByA").Find(IndexKey.In<int?>([])));

        Expect(database, new SetSearch(1, [], [2], []), GridRows.All, reverse);
        Expect(database, new SetSearch(4, [1], ["b"], []), GridRows.All, reverse);
        Expect(database, new SetSearch(1, [], [9], []), GridRows.All, reverse);
    }

    // The matches of a set of two values change from one value to the other in the middle of the answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offset_and_Limit_count_across_the_border_of_two_values(bool reverse)
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8", GridRows.All);
        var byClass = database.Set<Row>().Index("ByABCD");
        var byName = database.Set("Row").Index("ByABCD");

        foreach (var search in new[] { new SetSearch(4, [], [3, 1], []), new SetSearch(4, [1], ["c", "a"], []) })
        {
            var ids = search.Answer(GridRows.All, reverse).Select(entry => entry.Id).ToList();
            var border = ids.Count / 2;

            foreach (var (offset, limit) in new (int, int?)[]
            {
                (0, border), (0, border + 1), (border - 1, 2), (border, 1), (border - 1, border + 1), (0, ids.Count), (ids.Count - 1, 1), (ids.Count - 1, 2),
                (border + 1, null), (ids.Count, 1), (ids.Count + 5, null),
            })
            {
                var options = new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit };
                var expected = ids.Skip(offset).Take(limit ?? ids.Count);
                var hasMore = limit is { } most && offset + most < ids.Count;
                var classes = byClass.Find(search.Key(), options);
                var records = byName.Find(search.Key(), options);

                Assert.Equal(expected, classes.Items.Select(row => row.Id));
                Assert.Equal(expected, records.Items.Select(record => record.Get<long>("Id")));
                Assert.Equal(hasMore, classes.HasMore);
                Assert.Equal(hasMore, records.HasMore);
            }
        }
    }

    // 32 bytes for each value given and 24 for their array (LatticeDatabaseOptions.ReadMemoryLimit), whether they match
    // or not.
    [Fact]
    public async Task Values_of_a_set_count_against_the_memory_limit_from_the_first_step_and_the_refusal_names_it()
    {
        await using var database = await WalkSchema.OpenAsync("Utf8", readMemoryLimit: 24 + (100 * 32));
        await database.Set<Row>().InsertAsync(WalkRows.Of(1, a: 1));
        var byA = database.Set<Row>().Index("ByA");
        var fitting = SetOf(100);
        var tooMany = SetOf(101);

        Assert.Empty(byA.Find(fitting));
        Assert.Empty(byA.Find(fitting, new LatticeFindOptions()).Items);
        Assert.Equal(1L, Assert.Single(byA.Find(IndexKey.In<int?>([1]))).Id);

        // The lazy search is refused at its first step, as at every further one, and not when it is made.
        using var steps = byA.Find(tooMany).GetEnumerator();

        ExpectReadMemory(() => steps.MoveNext());
        ExpectReadMemory(() => steps.MoveNext());
        ExpectReadMemory(() => byA.Find(tooMany, new LatticeFindOptions()));

        // None of them the value of the row.
        static IndexKey SetOf(int count) => IndexKey.In<int?>([.. Enumerable.Range(10, count)]);

        static void ExpectReadMemory(Action search)
        {
            var refusal = Assert.Throws<LatticeException>(search);

            Assert.Equal(LatticeErrorEnum.ReadLimitExceeded, refusal.Error);
            Assert.Equal(LatticeLimitEnum.ReadMemory, refusal.Limit);
        }
    }

    [Fact]
    public async Task Array_changed_after_the_key_was_made_changes_nothing_and_the_key_serves_again()
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8", GridRows.All);
        var byA = database.Set<Row>().Index("ByA");
        var values = new int?[] { 3, 1 };
        var key = IndexKey.In(values);

        values[0] = 2;

        for (var search = 0; search < 2; search++)
        {
            Assert.Equal(
                GridRows.All.Where(row => row.A is 1 or 3).Select(row => row.Id).Order(),
                byA.Find(key).Select(row => row.Id).Order());
        }
    }

    [Fact]
    public async Task Child_at_the_position_of_the_last_write_finds_the_union()
    {
        Row[] rows = [.. GridRows.All.Where(row => row.D is null)];
        await using var master = await TestDatabases.OpenListeningMasterAsync(WalkSchema.Utf8);
        await using var child = await TestDatabases.OpenChildAsync(master);

        foreach (var row in rows)
        {
            await master.Set<Row>().InsertAsync(row.Copy());
        }

        await child.WaitForPositionAsync(master.Position, TestWait.Bound);

        Expect(child, new SetSearch(3, [1], ["c", null, "a"], [2L]), rows, reverse: false);
        Expect(child, new SetSearch(4, [], [3, 1], [], RangeEnd.Including("b")), rows, reverse: true);
    }

    // The searches with a set on the field at the place: as the last field of an index, with fields left free after it,
    // followed by a value, by a range, and by a value and a range. The value 2 or "b" lies between those of the set. A
    // range has its lower end, its upper end or both.
    private static IEnumerable<SetSearch> SearchesAt(int place)
    {
        object?[] before = [.. new object?[] { 1, "a", 2L }.Take(place)];
        object?[][] sets = place switch
        {
            0 => [[3, 1], [null, 3, 1], [3, 9]],
            1 => [["c", "a"], ["a", null, "c"], ["c", "none"]],
            2 => [[3L, 1L], [1L, null, 3L], [3L, 9L]],
            _ => [["Y", "x"], [null, "X"], ["y", "none"]],
        };
        object?[] after = [.. new object?[] { "b", 3L, "X" }.Skip(place)];
        (RangeEnd? From, RangeEnd? To)[][] ranges =
        [
            [(RangeEnd.Including("b"), null), (null, RangeEnd.Excluding("c")), (RangeEnd.Excluding("a"), RangeEnd.Including("b"))],
            [(RangeEnd.Excluding(1L), null), (null, RangeEnd.Including(2L)), (RangeEnd.Including(2L), RangeEnd.Excluding(3L))],
            [(RangeEnd.Including("Y"), null), (null, RangeEnd.Excluding("Y")), (RangeEnd.Including("X"), RangeEnd.Excluding("Y"))],
        ];

        foreach (var set in sets)
        {
            yield return new SetSearch(place + 1, before, set, []);

            if (place == 3)
            {
                continue;
            }

            yield return new SetSearch(4, before, set, []);
            yield return new SetSearch(4, before, set, [after[0]]);
            yield return new SetSearch(4, before, set, after);
            yield return new SetSearch(4, before, set, [null]);

            if (place > 0)
            {
                yield return new SetSearch(4, [.. before.SkipLast(1), null], set, []);
            }

            foreach (var (from, to) in ranges[place])
            {
                yield return new SetSearch(4, before, set, [], from, to);
            }

            if (place == 2)
            {
                continue;
            }

            foreach (var (from, to) in ranges[place + 1])
            {
                yield return new SetSearch(4, before, set, [after[0]], from, to);
            }
        }
    }

    // The answer of the search over the rows, through the class and by name, and in the order of the index by the lazy
    // Find too.
    private static void Expect(ILatticeDatabase database, SetSearch search, IReadOnlyList<Row> rows, bool reverse)
    {
        var expected = search.Answer(rows, reverse);
        var options = new LatticeFindOptions { Reverse = reverse };
        var byClass = database.Set<Row>().Index(search.Index);
        var byName = database.Set("Row").Index(search.Index);

        search.Model.Expect($"{search} through the class", expected, [.. byClass.Find(search.Key(), options).Items.Select(SetSearch.EntryOf)]);
        search.Model.Expect($"{search} by name", expected, [.. byName.Find(search.Key(), options).Items.Select(SetSearch.EntryOf)]);

        if (!reverse)
        {
            search.Model.Expect($"{search} by the lazy Find through the class", expected, [.. byClass.Find(search.Key()).Select(SetSearch.EntryOf)]);
            search.Model.Expect($"{search} by the lazy Find by name", expected, [.. byName.Find(search.Key()).Select(SetSearch.EntryOf)]);
        }
    }
}
