using Moltaro.Lattice.Tests.Indexes.ValueBinding;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Tests.Indexes.Keys;

// What a key by the beginning of a text has to be (IndexKey.StartsWith), checked before anything is searched: it stands last, as
// a range does, in a field that takes a text, and the text is one that a search for an equal one would take.
public sealed class BeginningOfATextTests
{
    private static readonly IndexKey[] Beginnings =
    [
        IndexKey.StartsWith("a"),
        IndexKey.All.ThenStartsWith(""),
        IndexKey.Equal(1).ThenStartsWith("a"),
        IndexKey.In<int>([1, 2]).ThenStartsWith("a"),
        IndexKey.Equal(1, 2, 3, 4).ThenEqual(5).ThenStartsWith("a"),
    ];

    [Fact]
    public void Nothing_follows_the_beginning_of_a_text()
    {
        foreach (var key in Beginnings)
        {
            Assert.Throws<InvalidOperationException>(() => key.ThenEqual("b"));
            Assert.Throws<InvalidOperationException>(() => key.ThenIn(["b"]));
            Assert.Throws<InvalidOperationException>(() => key.ThenIn<string>([]));
            Assert.Throws<InvalidOperationException>(() => key.Range(IndexBound.Inclusive("b"), null));
            Assert.Throws<InvalidOperationException>(() => key.ThenStartsWith("b"));
            Assert.Throws<InvalidOperationException>(() => key.ThenStartsWith(""));
        }
    }

    [Fact]
    public void Beginning_of_a_text_follows_no_range()
    {
        IndexKey[] ranges =
        [
            IndexKey.All.Range(IndexBound.Inclusive("a"), null),
            IndexKey.Equal(1).Range(null, IndexBound.Exclusive("b")),
            IndexKey.In<int>([1, 2]).Range(IndexBound.Inclusive("a"), IndexBound.Exclusive("b")),
        ];

        foreach (var key in ranges)
        {
            Assert.Throws<InvalidOperationException>(() => key.ThenStartsWith("a"));
        }
    }

    [Fact]
    public void Default_key_takes_no_beginning_of_a_text()
    {
        Assert.Throws<InvalidOperationException>(() => default(IndexKey).ThenStartsWith("a"));
    }

    [Fact]
    public void Null_is_no_beginning_of_a_text()
    {
        Assert.Equal("prefix", Assert.Throws<ArgumentNullException>(() => IndexKey.StartsWith(null!)).ParamName);
        Assert.Equal("prefix", Assert.Throws<ArgumentNullException>(() => IndexKey.Equal(1).ThenStartsWith(null!)).ParamName);
    }

    [Fact]
    public async Task Field_that_takes_no_text_has_no_beginning_to_ask_for()
    {
        await using var database = await BindingSchema.OpenAsync("Utf8");

        foreach (var field in BindingSchema.ScalarFields.Concat(["Level", "Wide", "Rights", "Count"]))
        {
            ExpectRefused(database, "Item", $"By{field}", IndexKey.StartsWith("a"));
            ExpectRefused(database, "Item", $"By{field}", IndexKey.StartsWith(""));
        }
    }

    // Depot is a reference to a key of a text and a number, which is one value of an index, and Owner one to an Int64.
    [Fact]
    public async Task Reference_to_a_key_that_is_no_text_has_no_beginning_to_ask_for()
    {
        EveryIndex[] indexes = [.. new[] { "Depot", "Owner" }.Select(name => new EveryIndex($"By{name}", [EveryField.All.Single(field => field.Name == name)], Unique: false))];
        await using var database = await TestDatabases.OpenMasterAsync(EverySchema.Compile<long>("Int64", "Utf8", indexes));

        ExpectRefused(database, "Every", "ByDepot", IndexKey.StartsWith("a"));
        ExpectRefused(database, "Every", "ByOwner", IndexKey.StartsWith("a"));
    }

    // ByTriple is over an Int32, a String and a Decimal.
    [Fact]
    public async Task Beginning_of_a_text_is_asked_of_the_field_after_the_values_of_the_key()
    {
        await using var database = await BindingSchema.OpenAsync("Utf8");

        ExpectRefused(database, "Item", "ByTriple", IndexKey.StartsWith("a"));
        ExpectRefused(database, "Item", "ByTriple", IndexKey.Equal(1, "a").ThenStartsWith("a"));
        ExpectRefused(database, "Item", "ByTriple", IndexKey.Equal(1, "a", 1m).ThenStartsWith("a"));
        ExpectRefused(database, "Item", "ByExact", IndexKey.Equal("a").ThenStartsWith("a"));
    }

    // Half a surrogate pair at either end, or between two characters. Not in attributes, which keep no such text.
    [Theory]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task Half_a_character_is_refused_as_the_beginning_of_a_text_as_it_is_as_a_value(string encoding)
    {
        await using var database = await BindingSchema.OpenAsync(encoding);

        foreach (var text in new[] { "\uD83D", "a\uD83D", "\uDE00", "\uDE00a", "a\uD83Db" })
        {
            foreach (var index in new[] { "ByExact", "ByFolded" })
            {
                ExpectRefused(database, "Item", index, IndexKey.Equal(text));
                ExpectRefused(database, "Item", index, IndexKey.StartsWith(text));
            }
        }
    }

    // By name, by every member that takes a key which several entities can match.
    private static void ExpectRefused(ILatticeDatabase database, string entityType, string indexName, IndexKey key)
    {
        var index = database.Set(entityType).Index(indexName);

        ArgumentRefusal.Expect(() => index.Find(key), $"the key of {indexName} by Find");
        ArgumentRefusal.Expect(() => index.Find(key, new LatticeFindOptions()), $"the key of {indexName} by Find with options");
        ArgumentRefusal.Expect(() => index.Condition(key), $"the key of {indexName} by Condition");
        ArgumentRefusal.Expect(() => index.Count(key), $"the key of {indexName} by Count");
    }
}
