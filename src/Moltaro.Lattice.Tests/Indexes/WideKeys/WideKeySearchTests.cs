namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// A search by a key as wide as its index, of four, five and six fields, by name and through a class (IndexKey.ThenEqual).
// The answers come from the rows of WideSchema.
public sealed class WideKeySearchTests
{
    private static readonly string[] Indexes = ["ByFour", "ByFive", "BySix"];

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
        var range = values == 4 ? IndexBound.Inclusive(1) : IndexBound.Inclusive("a");
        var key = WideSchema.Key(leading, inEqual: 4).Range(range, null);

        // A null comes after every value of its field, and no range holds one.
        var matches = WideSchema.Rows
            .Where(row => row.Values().Take(values).SequenceEqual(leading) && row.Values()[values] is not null)
            .OrderBy(row => row.E)
            .ThenBy(row => row.F is null)
            .ThenBy(row => row.F, StringComparer.Ordinal)
            .Select(row => row.Id);
        List<long> expected = [.. reverse ? matches.Reverse() : matches];
        var options = new LatticeFindOptions { Reverse = reverse };

        Assert.Equal(expected, database.Set<Wide>().Index("BySix").Find(key, options).Items.Select(row => row.Id));
        Assert.Equal(expected, database.Set("Wide").Index("BySix").Find(key, options).Items.Select(record => record.Get<long>("Id")));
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

    private static void ExpectRefused(ILatticeDatabase database, string index, IndexKey key, string what)
    {
        ArgumentRefusal.Expect(() => database.Set<Wide>().Index(index).Find(key), $"{what} through the class");
        ArgumentRefusal.Expect(() => database.Set("Wide").Index(index).Find(key, new LatticeFindOptions()), $"{what} by name");
    }
}
