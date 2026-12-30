using Moltaro.Lattice.Tests.Indexes.Model;

namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// A search by a key as wide as its index, of four, five and six fields, by name and through a class (IndexKey.ThenEqual).
// The answers come from the rows of WideSchema.
public sealed class WideKeySearchTests
{
    private static readonly string[] Indexes = ["ByFour", "ByFive", "BySix"];

    private static readonly IndexModel Order = new([.. Enumerable.Repeat(IndexModel.ByValue, 6)]);

    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Key_of_every_field_finds_the_entities_with_its_values_and_a_null_in_any_position(int fields)
    {
        await using var database = await OpenAsync();
        object?[] full = [.. new object?[] { 1, "a", 2L, "b", 1, "a" }.Take(fields)];

        // No null, a null at each place alone, and nothing but nulls.
        List<object?[]> keys = [full, new object?[fields]];

        for (var place = 0; place < fields; place++)
        {
            var values = full.ToArray();
            values[place] = null;
            keys.Add(values);
        }

        foreach (var values in keys)
        {
            var expected = WideSchema.Rows.Where(row => row.Values().Take(fields).SequenceEqual(values)).Select(row => row.Id).Order().ToList();

            foreach (var inEqual in new[] { 1, 4 })
            {
                var key = WideSchema.Key(values, inEqual);

                Assert.Equal(expected, database.Set<Wide>().Index(Indexes[fields - 4]).Find(key).Select(row => row.Id).Order());
                Assert.Equal(expected, database.Set("Wide").Index(Indexes[fields - 4]).Find(key).Select(record => record.Get<long>("Id")).Order());
            }
        }
    }

    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task Range_after_four_and_five_values_finds_the_entities_in_it_in_the_order_of_the_index(int values, bool reverse)
    {
        await using var database = await OpenAsync();
        object?[] leading = [.. new object?[] { 1, null, 2L, "b", 2 }.Take(values)];

        // With a third value of E and of F, a range can leave something out at both ends.
        Wide[] beyond =
        [
            new() { Id = 1001, A = 1, C = 2, D = "b", E = 3, F = "b" },
            new() { Id = 1002, A = 1, C = 2, D = "b", E = 2, F = "c" },
        ];
        await WideSchema.InsertAsync(database, beyond);

        var low = RangeEnd.Excluding(values == 4 ? 1 : "a");
        var high = RangeEnd.Excluding(values == 4 ? 3 : "c");
        ModelEntry[] entries = [.. WideSchema.Rows.Concat(beyond).Select(EntryOf)];

        foreach (var (from, to) in new (RangeEnd?, RangeEnd?)[] { (low, null), (null, high), (low, high) })
        {
            var expected = Order.Answer(entries, new ModelSearch(leading, from, to, reverse));
            var key = WideSchema.Key(leading, inEqual: 4).Range(from?.Bound(), to?.Bound());

            Expect(database, $"from {from} to {to}", key, reverse, expected);
        }
    }

    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Set_in_a_key_of_more_than_four_values_finds_the_union_in_the_order_of_the_index(bool reverse)
    {
        await using var database = await OpenAsync();
        var four = IndexKey.Equal(1, (string?)null, 2L, "b");

        // Each key and what it asks of the fields A to F.
        (string What, IndexKey Key, Func<Wide, bool> Matches)[] searches =
        [
            ("a set on the fifth field", four.ThenIn<int?>([null, 2]),
                row => IsInFour(row) && row.E is null or 2),
            ("a set on the fifth field and a value after it", four.ThenIn([2, 1]).ThenEqual("b"),
                row => IsInFour(row) && row.E is 1 or 2 && row.F == "b"),
            ("a set on the fifth field and a range after it", four.ThenIn([2, 1]).Range(IndexBound.Exclusive("a"), null),
                row => IsInFour(row) && row.E is 1 or 2 && row.F == "b"),
            ("a set on the sixth field", four.ThenEqual(2).ThenIn<string?>([null, "a"]),
                row => IsInFour(row) && row.E == 2 && row.F is null or "a"),
            ("a set on the first field of six", IndexKey.In<int?>([2, 1]).ThenEqual<string?>(null).ThenEqual(2L).ThenEqual("b").ThenEqual<int?>(null).ThenEqual("a"),
                row => row is { A: 1 or 2, B: null, C: 2, D: "b", E: null, F: "a" }),
            ("a set on the third field of six", IndexKey.Equal(1, "a").ThenIn<long?>([null, 2, 1]).ThenEqual("b").ThenEqual(1).ThenEqual("a"),
                row => row is { A: 1, B: "a", C: null or 1 or 2, D: "b", E: 1, F: "a" }),
        ];

        foreach (var (what, key, matches) in searches)
        {
            List<ModelEntry> expected = [.. WideSchema.Rows.Where(matches).Select(EntryOf)];

            expected.Sort((left, right) => Order.CompareKeys(left.Key, right.Key));

            if (reverse)
            {
                expected.Reverse();
            }

            Expect(database, what, key, reverse, expected);
        }

        static bool IsInFour(Wide row) => row is { A: 1, B: null, C: 2, D: "b" };
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Key_with_more_values_than_the_index_has_fields_is_refused_when_it_is_used()
    {
        await using var database = await OpenAsync();
        object?[] values = [1, "a", 2L, "b", 1, "a"];
        var six = WideSchema.Key(values, inEqual: 4);

        ExpectRefused(database, "ByFour", WideSchema.Key(values[..5], inEqual: 4), "five values for four fields");
        ExpectRefused(database, "ByFour", WideSchema.Key(values[..4], inEqual: 4).ThenIn([1, 2]), "a set after four values for four fields");
        ExpectRefused(database, "ByFive", six, "six values for five fields");
        ExpectRefused(database, "BySix", six.ThenEqual(1), "seven values for six fields");
        ExpectRefused(database, "BySix", six.Range(IndexBound.Inclusive(1), null), "a range after six values for six fields");
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Adding_a_value_leaves_the_key_it_is_added_to_as_it_was()
    {
        await using var database = await OpenAsync();
        var five = WideSchema.Key([1, "a", 2L, "b", 1], inEqual: 4);
        var first = five.ThenEqual("a");
        var second = five.ThenEqual("b");
        var bySix = database.Set<Wide>().Index("BySix");

        Assert.Equal("a", Assert.Single(bySix.Find(first)).F);
        Assert.Equal("b", Assert.Single(bySix.Find(second)).F);
        Assert.Equal(["a", "b", null], bySix.Find(five).Select(row => row.F));
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Child_at_the_position_of_the_last_write_finds_by_a_key_of_six_fields()
    {
        Wide[] rows = [.. WideSchema.Rows.Where(row => row is { A: 1, B: "a", C: null })];
        await using var master = await TestDatabases.OpenListeningMasterAsync(WideSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);

        await WideSchema.InsertAsync(master, rows);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);

        foreach (var row in rows)
        {
            Assert.Equal(row.Id, Assert.Single(child.Set<Wide>().Index("BySix").Find(WideSchema.Key(row.Values(), inEqual: 4))).Id);
        }
    }

    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(WideSchema.Schema);
        await WideSchema.InsertAsync(database, WideSchema.Rows);

        return database;
    }

    // The answer of BySix, where no two rows share a key, through the class and by name.
    private static void Expect(ILatticeDatabase database, string what, IndexKey key, bool reverse, IReadOnlyList<ModelEntry> expected)
    {
        var options = new LatticeFindOptions { Reverse = reverse };

        Order.Expect($"{what} through the class", expected, [.. database.Set<Wide>().Index("BySix").Find(key, options).Items.Select(EntryOf)]);
        Order.Expect($"{what} by name", expected, [.. database.Set("Wide").Index("BySix").Find(key, options).Items.Select(EntryOf)]);
    }

    private static ModelEntry EntryOf(Wide row) => new(row.Id, row.Values());

    private static ModelEntry EntryOf(LatticeRecord record) =>
        new(record.Get<long>("Id"), [record["A"], record["B"], record["C"], record["D"], record["E"], record["F"]]);

    private static void ExpectRefused(ILatticeDatabase database, string index, IndexKey key, string what)
    {
        ArgumentRefusal.Expect(() => database.Set<Wide>().Index(index).Find(key), $"{what} through the class");
        ArgumentRefusal.Expect(() => database.Set("Wide").Index(index).Find(key, new LatticeFindOptions()), $"{what} by name");
    }
}
