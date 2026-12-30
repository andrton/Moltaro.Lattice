using Moltaro.Lattice.Tests.Indexes.Model;
using Moltaro.Lattice.Tests.Indexes.Unique;
using Moltaro.Lattice.Tests.Indexes.ValueBinding;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// The values of a set (IndexKey): those the comparison of the field holds equal are one, a null stands where Equal takes
// one, and a value the field cannot hold is refused when the key is used, as in Equal.
public sealed class SetValueTests
{
    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData("1 and 1L")]
    [InlineData("letter case")]
    [InlineData("the scale of a Decimal")]
    [InlineData("both zeros")]
    [InlineData("every NaN")]
    [InlineData("null")]
    public async Task Equal_values_of_a_set_find_each_entity_once(string form)
    {
        var otherNaN = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001);

        // The field, the stored values, the set, and its distinct values in the order of the index.
        (string Field, object?[] Stored, IndexKey Key, object?[] Distinct) search = form switch
        {
            "1 and 1L" => ("Int32", [1, 2, 1, 3, null], IndexKey.In<object>([2, 1, 1L, (short)1, 2]), [1, 2]),
            "letter case" => ("Folded", ["Paid", "PAID", "new", null], IndexKey.In(["PAID", "paid", "Paid"]), ["paid"]),
            "the scale of a Decimal" => ("Decimal", [1m, 1.000m, 2m, null], IndexKey.In([1.0m, 1.00m]), [1m]),
            "both zeros" => ("Float64", [0.0, -0.0, 1.0, null], IndexKey.In([-0.0, 0.0]), [0.0]),
            "every NaN" => ("Float64", [double.NaN, otherNaN, 1.0, 2.0, null], IndexKey.In([1.0, double.NaN, otherNaN]), [double.NaN, 1.0]),
            _ => ("Int32", [1, null, 2, null], IndexKey.In<int?>([null, 1, null]), [1, null]),
        };
        var order = search.Field == "Folded" ? IndexModel.WithoutCase : null;
        var stored = BindingSearch.Numbered(search.Stored);
        List<Stored> expected = [.. search.Distinct.SelectMany(value => BindingSearch.Equal(stored, value, order))];
        List<Stored> reversed = [.. Enumerable.Reverse(expected)];

        await using var database = await BindingSchema.OpenAsync();
        await BindingSearch.InsertAsync(database, search.Field, stored);

        await BindingSearch.ExpectAsync(database, search.Field, search.Key, reverse: false, expected, form, order);
        await BindingSearch.ExpectAsync(database, search.Field, search.Key, reverse: true, reversed, $"{form} in reverse", order);
    }

    // Any number of accounts may have no email, so a null member of a set finds several through a unique index.
    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Null_in_a_set_on_a_unique_index_finds_every_entity_without_a_value()
    {
        await using var database = await TestData.OpenMasterAsync(schema: UniqueSchemas.Accounts);
        var accounts = database.Set<Account>();

        await accounts.InsertAsync(new Account { Id = 1, Login = "a", Tenant = "t" });
        await accounts.InsertAsync(new Account { Id = 2, Login = "b", Tenant = "t" });
        await accounts.InsertAsync(new Account { Id = 3, Login = "c", Tenant = "t", Email = "ada@t" });
        await accounts.InsertAsync(new Account { Id = 4, Login = "d", Tenant = "t", Email = "bob@t" });
        await accounts.InsertAsync(new Account { Id = 5, Login = "e", Tenant = "u" });

        var key = IndexKey.Equal("t").ThenIn<string?>([null, "ada@t", null]);
        var byClass = accounts.Index("ByTenantAndEmail");
        var reversed = byClass.Find(key, new LatticeFindOptions { Reverse = true });

        Assert.Equal([1L, 2L, 3L], UniqueSchemas.IdsOf(byClass.Find(key)));
        Assert.Equal([1L, 2L, 3L], UniqueSchemas.IdsOf(database.Set("Account").Index("ByTenantAndEmail").Find(key)));
        Assert.Equal(3L, byClass.Find(key).First().Id);
        Assert.Equal(3L, reversed.Items[^1].Id);
        Assert.Equal(3, reversed.Items.Count);
    }

    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData("a String for an Int32")]
    [InlineData("an integer beyond the range")]
    [InlineData("text that is not well-formed")]
    [InlineData("a null for a field that is never null")]
    [InlineData("a value of a type no field has")]
    public async Task Value_the_field_cannot_hold_among_good_ones_is_refused_when_the_key_is_used(string value)
    {
        var (index, key) = value switch
        {
            "a String for an Int32" => ("ByInt32", IndexKey.In<object>([1, "high"])),
            "an integer beyond the range" => ("ByInt32", IndexKey.In([1, long.MaxValue])),
            "text that is not well-formed" => ("ByExact", IndexKey.In(["a", "\ud800"])),
            "a null for a field that is never null" => ("ByCount", IndexKey.In<int?>([1, null])),
            _ => ("ByInt32", IndexKey.In<object>([1, new Uri("https://example.org")])),
        };

        await using var database = await BindingSchema.OpenAsync();

        await BindingSearch.ExpectRefusedAsync(database, index, key, value);
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public void Second_set_and_anything_after_the_range_of_a_set_are_InvalidOperationException()
    {
        var set = IndexKey.In([1, 2]);
        var ranged = set.Range(IndexBound.Inclusive("a"), null);

        Assert.Throws<InvalidOperationException>(() => set.ThenIn(["a", "b"]));
        Assert.Throws<InvalidOperationException>(() => set.ThenEqual("a").ThenIn([1L]));
        Assert.Throws<InvalidOperationException>(() => IndexKey.Equal(1).ThenIn<string>([]).ThenIn([1L]));
        Assert.Throws<InvalidOperationException>(() => ranged.ThenIn([1L]));
        Assert.Throws<InvalidOperationException>(() => ranged.ThenEqual(1L));
        Assert.Throws<InvalidOperationException>(() => ranged.Range(IndexBound.Inclusive(1L), null));
    }
}
