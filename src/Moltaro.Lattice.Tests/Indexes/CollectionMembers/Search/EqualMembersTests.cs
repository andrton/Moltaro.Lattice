using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// Members the comparison of their type holds equal count once: the same one twice in a List, a text in two cases, a number in
// two scales. Of two, either can go, and the entity is found by them until the other one does.
public sealed class EqualMembersTests
{
    public static TheoryData<string, bool, bool> Cases =>
        new MatrixTheoryData<string, bool, bool>(["Exact", "Folded", "Region", "Decimal", "Float64", "Int32"], [true, false], [true, false]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Entity_with_two_equal_members_comes_once_and_is_found_until_both_have_gone(string type, bool firstGoes, bool byUpdate)
    {
        var (one, other) = PairOf(type);
        var kept = firstGoes ? other : one;
        var access = ShelfAccess.Of(type);
        await using var database = await TestDatabases.OpenMasterAsync(access.Compile("Utf8"));
        var shelf = new ShelfRow(1) { Elements = [one, other], Lines = [LineOf(one), LineOf(other)] };
        await access.InsertAsync(database, shelf);

        ExpectFound(1);

        if (byUpdate)
        {
            await UpdateAsync(update => update.ListRemove("Elements", firstGoes ? 0 : 1));
            await UpdateAsync(update => update.ListRemove("Lines", firstGoes ? 0 : 1));
        }
        else
        {
            await access.ReplaceAsync(database, shelf with { Elements = [kept], Lines = [LineOf(kept)] });
        }

        ExpectFound(1);

        if (byUpdate)
        {
            await UpdateAsync(update => update.ListRemove("Elements", 0));
            await UpdateAsync(update => update.ListRemove("Lines", 0));
        }
        else
        {
            await access.ReplaceAsync(database, shelf with { Elements = [], Lines = [] });
        }

        ExpectFound(0);

        void ExpectFound(int count)
        {
            var shelves = database.Set("Shelf");

            foreach (var value in new[] { one, other })
            {
                Assert.Equal(count, shelves.Index("ByElement").Find(IndexKey.Equal(value)).Count());
                Assert.Equal(count, shelves.Index("ByLineAndNote").Find(IndexKey.Equal(value)).Count());
            }

            foreach (var index in new[] { "ByElement", "ByRowAndLine" })
            {
                var page = shelves.Index(index).Find(IndexKey.All, new LatticeFindOptions { Limit = 1 });

                Assert.Equal((count, false), (page.Items.Count, page.HasMore));
            }
        }

        async Task UpdateAsync(Action<LatticeUpdate> command)
        {
            var update = database.Set("Shelf").CreateUpdate(1L);
            command(update);
            await update.CommitAsync();
        }
    }

    private static (object One, object Other) PairOf(string type) => type switch
    {
        "Exact" => ("steel", "steel"),
        "Folded" => ("steel", "STEEL"),
        "Region" => (new string('s', 100), new string('S', 100)),
        "Decimal" => (1.0m, 1.00m),
        "Float64" => (0.0, -0.0),
        _ => (7, 7),
    };

    private static ShelfRowLine LineOf(object value) => new(value, Number: 1, HasInner: false, Inner: null);
}
