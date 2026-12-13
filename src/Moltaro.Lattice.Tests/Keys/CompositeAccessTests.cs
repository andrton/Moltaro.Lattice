namespace Moltaro.Lattice.Tests.Keys;

public sealed class CompositeAccessTests
{
    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Declared_and_fitting_parts_address_the_same_entity_in_records_classes_and_borrowed_views()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Stock.Schema());
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var write = await stocks.InsertAsync(new Stock { Rank = 4 });
        var session = new LatticeSession(write.Position);
        var key = PrimaryKey.Create("ſOUTH", 7UL, "A");
        object boxed = PrimaryKey.Create("South", (short)7, "A");

        Assert.Equal(4, stocks.Get(key)!.Rank);
        Assert.Equal(4, records.Get(boxed)!["Rank"]);
        Assert.True(stocks.TryGet(boxed, out var item));
        Assert.True(records.TryGet(key, out var record));
        Assert.Equal(item.Zone, record["Zone"]);
        Assert.True(records.TryGet(boxed, out _, out var revision));
        Assert.True(stocks.TryGet(key, out _, out var same));
        Assert.Equal(revision, same);
        Assert.Equal(revision, (await stocks.GetAsync(boxed, session)).Revision);
        Assert.Equal(revision, (await records.GetAsync(key, session)).Revision);

        Assert.True(stocks.TryView(key, static (StockView view) =>
            (view.Zone.GetString(), view.Number, view.Code.GetString()), out var parts));
        Assert.Equal(("South", (short)7, "A"), parts);
        Assert.True(records.TryView(boxed, static view => view["Number"].Get<short>(), out var number));
        Assert.Equal(7, number);
        Assert.True(stocks.TryView(boxed, 2, static (StockView view, int add) => view.Rank + add, out var rank));
        Assert.Equal(6, rank);
        Assert.True(records.TryView(key, 1, static (view, add) => view["Rank"].Get<int>() + add, out rank));
        Assert.Equal(5, rank);
        Assert.Equal(4, (await records.ViewAsync(key, session, static view => view["Rank"].Get<int>())).Result);
        Assert.Equal(4, (await stocks.ViewAsync(boxed, session, static (StockView view) => view.Rank)).Result);
        Assert.Equal(6, (await records.ViewAsync(boxed, session, 2, static (view, add) => view["Rank"].Get<int>() + add)).Result);
        Assert.Equal(6, (await stocks.ViewAsync(key, session, 2, static (StockView view, int add) => view.Rank + add)).Result);

        foreach (var missing in new[] { PrimaryKey.Create("North", 7, "A"), PrimaryKey.Create("South", 8, "A"), PrimaryKey.Create("South", 7, "a") })
        {
            Assert.Null(stocks.Get(missing));
            Assert.Null(records.Get(missing));
            Assert.False(records.TryGet(missing, out _));
            Assert.False(stocks.TryGet(missing, out _, out _));
            Assert.False((await records.GetAsync(missing, session)).Found);
            Assert.False((await stocks.GetAsync(missing, session)).Found);
            Assert.False(records.TryView(missing, static _ => Unexpected(), out _));
            Assert.False(stocks.TryView(missing, static (StockView _) => Unexpected(), out _));
            Assert.False((await records.ViewAsync(missing, session, static _ => Unexpected())).Found);
            Assert.False((await stocks.ViewAsync(missing, session, static (StockView _) => Unexpected())).Found);
        }
    }

    private static int Unexpected() => throw new InvalidOperationException("A viewer ran for an absent key.");

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8", "Plain")]
    [InlineData("Utf8", "Dictionary")]
    [InlineData("Utf16", "Plain")]
    [InlineData("Utf16", "Dictionary")]
    public async Task Each_text_part_has_its_own_comparison_on_both_sides_of_the_inline_boundary(string encoding, string storage)
    {
        await using var database = await TestData.OpenMasterAsync(schema: Stock.Schema(encoding, storage));
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        int[] sizes = encoding == "Utf8" ? [63, 64, 65] : [31, 32, 33];
        foreach (var count in sizes)
        {
            var zone = "s\0" + new string('x', count - 2);
            var code = new string('b', count);
            var key = PrimaryKey.Create(zone.ToUpperInvariant(), 7, code);
            await records.InsertAsync(new Stock { Zone = zone, Code = code, Rank = count }.Record(records));
            Assert.Equal(zone, stocks.Get(key)!.Zone);
            Assert.Null(records.Get(PrimaryKey.Create(zone, 7L, code.ToUpperInvariant())));
            await stocks.UpsertAsync(new Stock { Zone = zone.ToUpperInvariant(), Code = code, Rank = count + 1 });
            Assert.Equal(zone, records.Get(key)!["Zone"]);
            Assert.Equal(count + 1, stocks.Get(key)!.Rank);
        }

        foreach (var (left, right) in new[] { ("ab", "c"), ("a", "bc"), ("", "abc"), ("abc", ""), ("a\0", "b"), ("a", "\0b") })
        {
            await stocks.InsertAsync(new Stock { Zone = left, Code = right, Rank = left.Length });
        }

        Assert.Equal(1, records.Get(PrimaryKey.Create("a", 7, "bc"))!["Rank"]);
        Assert.Equal(2, stocks.Get(PrimaryKey.Create("ab", 7, "c"))!.Rank);
        Assert.Equal(1, stocks.Get(PrimaryKey.Create("a", 7, "\0b"))!.Rank);
        Assert.Equal(2, records.Get(PrimaryKey.Create("a\0", 7, "b"))!["Rank"]);
        Assert.Equal(0, records.Get(PrimaryKey.Create("", 7, "abc"))!["Rank"]);
        Assert.Equal(3, stocks.Get(PrimaryKey.Create("abc", 7, ""))!.Rank);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Invalid_keys_fail_at_the_call_across_both_sets_even_with_a_cancelled_token()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Stock.Schema());
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var session = new LatticeSession();
        var token = new CancellationToken(canceled: true);
        using var batch = database.CreateWriteBatch();
        foreach (var key in new[] { default(PrimaryKey), PrimaryKey.Create("South", 7), PrimaryKey.Create("South", 7, "A", 0),
            PrimaryKey.Create(1, 7, "A"), PrimaryKey.Create("South", "7", "A"), PrimaryKey.Create("South", 7, Guid.Empty),
            PrimaryKey.Create("South", 32768, "A"), PrimaryKey.Create("\ud800", 7, "A"), PrimaryKey.Create("South", 7, "\udfff") })
        {
            object boxed = key;
            Assert.Throws<ArgumentException>("key", () => records.Get(key));
            Assert.Throws<ArgumentException>("key", () => stocks.Get(boxed));
            Assert.Throws<ArgumentException>(() => records.TryGet(boxed, out _));
            Assert.Throws<ArgumentException>(() => stocks.TryGet(key, out _, out _));
            Assert.Throws<ArgumentException>(() => records.TryView(key, static _ => 1, out _));
            Assert.Throws<ArgumentException>(() => stocks.TryView(boxed, static (StockView _) => 1, out _));
            Assert.Throws<ArgumentException>(() => { _ = records.GetAsync(key, session, token); });
            Assert.Throws<ArgumentException>(() => { _ = stocks.GetAsync(boxed, session, token); });
            Assert.Throws<ArgumentException>(() => { _ = records.ViewAsync(boxed, session, static _ => 1, token); });
            Assert.Throws<ArgumentException>(() => { _ = stocks.ViewAsync(key, session, static (StockView _) => 1, token); });
            Assert.Throws<ArgumentException>("key", () => records.CreateUpdate(boxed));
            Assert.Throws<ArgumentException>("key", () => stocks.CreateUpdate(key));
            Assert.Throws<ArgumentException>("key", () => { _ = records.DeleteAsync(boxed, session, token); });
            Assert.Throws<ArgumentException>("key", () => { _ = stocks.DeleteAsync(key, token); });
            Assert.Throws<ArgumentException>("key", () => batch.Delete<Stock>(boxed));
            Assert.Throws<ArgumentException>("key", () => batch.Delete("Stock", key));
        }

        Assert.Throws<ArgumentException>(() => records.Get("South"));
        Assert.Throws<ArgumentException>(() => stocks.Get(("South", 7, "A")));
        Assert.Throws<ArgumentException>(() => database.Set("Bin").Get(PrimaryKey.Create(1, 2)));
        Assert.Throws<ArgumentNullException>("key", () => stocks.Get<object>(null!));
        Assert.Throws<ArgumentNullException>("key", () => records.CreateUpdate<object>(null!));
        Assert.Throws<ArgumentNullException>("key", () => batch.Delete<Stock>(null!));
        Assert.Throws<ArgumentNullException>("key", () => batch.Delete<object>("Stock", null!));
    }
}
