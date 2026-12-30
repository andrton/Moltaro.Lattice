using Moltaro.Lattice.Tests.Indexes.Model;
using Moltaro.Lattice.Tests.Indexes.Walk;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// The answer to a set comes in the order of the values and not of their stored bytes, which differ for a negative
// number and for text beyond ASCII (docs/design/ordered-index.md, "Entries and their order"). In both encodings, in
// both directions, through a class and by name.
public sealed class SetOrderTests
{
    public static IEnumerable<TheoryDataRow<string, bool>> EncodingsAndDirections =>
        from encoding in new[] { "Utf8", "Utf16" }
        from reverse in new[] { false, true }
        select new TheoryDataRow<string, bool>(encoding, reverse);

    [Theory(Skip = SkipReason.NewSearches)]
    [MemberData(nameof(EncodingsAndDirections))]
    public async Task Set_with_negative_numbers_and_text_beyond_ASCII_finds_the_entities_in_the_order_of_the_index(string encoding, bool reverse)
    {
        await using var database = await WalkSchema.OpenWithAsync(encoding, WalkRows.All);
        object?[] numbers = [7, null, -1, int.MaxValue, int.MinValue];
        object?[] texts = ["～", WalkRows.LongSecond, "a", null, "\U0001F600", "", "A", WalkRows.LongFirst];
        object?[] longs = [5L, long.MinValue, null, -1L, long.MaxValue];

        Expect(database, new SetSearch(1, [], numbers, []), reverse);
        Expect(database, new SetSearch(4, [], numbers, []), reverse);

        foreach (var a in WalkRows.All.Select(row => row.A).Distinct())
        {
            Expect(database, new SetSearch(4, [a], texts, []), reverse);
        }

        foreach (var (a, b) in WalkRows.All.Select(row => (row.A, row.B)).Distinct())
        {
            Expect(database, new SetSearch(4, [a, b], longs, []), reverse);
        }
    }

    [Theory(Skip = SkipReason.NewSearches)]
    [MemberData(nameof(EncodingsAndDirections))]
    public async Task Set_of_composite_references_finds_the_entities_in_the_order_of_the_key_of_the_target(string encoding, bool reverse)
    {
        // In the order of the index: by the name, where U+1F600 comes before U+FF5E, then by the number. The id of a
        // shipment is its place in that order.
        PrimaryKey?[] depots =
        [
            Depot("a", -1), Depot("a", 5), Depot("\U0001F600", -1), Depot("\U0001F600", 5),
            Depot("～", -1), Depot("～", 0), Depot("～", 5), null,
        ];

        await using var database = await TestDatabases.OpenMasterAsync(Shipment.Schema(encoding));

        for (var id = depots.Length; id > 0; id--)
        {
            await database.Set<Shipment>().InsertAsync(new Shipment { Id = id, Depot = depots[id - 1] });
        }

        // The depot 5 of "a" is there twice, once with an integer of another width.
        var key = IndexKey.In<PrimaryKey?>(
            [Depot("～", 5), null, Depot("a", 5), Depot("～", -1), Depot("\U0001F600", -1), PrimaryKey.Create("a", 5L), Depot("a", -1), Depot("none", 1)]);
        long[] expected = reverse ? [8, 7, 5, 3, 2, 1] : [1, 2, 3, 5, 7, 8];
        var options = new LatticeFindOptions { Reverse = reverse };

        Assert.Equal(expected, database.Set<Shipment>().Index("ByDepot").Find(key, options).Items.Select(shipment => shipment.Id));
        Assert.Equal(expected, database.Set("Shipment").Index("ByDepot").Find(key, options).Items.Select(record => record.Get<long>("Id")));
    }

    private static PrimaryKey? Depot(string name, int number) => PrimaryKey.Create(name, number);

    private static void Expect(ILatticeDatabase database, SetSearch search, bool reverse)
    {
        List<ModelEntry> expected = search.Answer(WalkRows.All, reverse);
        var options = new LatticeFindOptions { Reverse = reverse };

        search.Model.Expect($"{search} through the class", expected, [.. database.Set<Row>().Index(search.Index).Find(search.Key(), options).Items.Select(SetSearch.EntryOf)]);
        search.Model.Expect($"{search} by name", expected, [.. database.Set("Row").Index(search.Index).Find(search.Key(), options).Items.Select(SetSearch.EntryOf)]);
    }
}
