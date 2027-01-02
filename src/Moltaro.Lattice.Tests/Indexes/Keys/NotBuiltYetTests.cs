using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.Keys;

// The engine neither searches by the beginning of a text nor counts: a call that is right says so, and never answers as if
// nothing were there.
public sealed class NotBuiltYetTests
{
    [Fact]
    public async Task Search_and_a_condition_by_the_beginning_of_a_text_and_a_count_are_not_supported_and_name_their_index()
    {
        await using var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);

        Expect(database.Set<Product>().Index("ByWord"), IndexKey.StartsWith("scr"));
        Expect(database.Set("Product").Index("ByWord"), IndexKey.StartsWith(""));
        Expect(database.Set<Product>().Index("ByText"), IndexKey.Equal(1).ThenStartsWith("st"));
        Expect(database.Set("Product").Index("ByText"), IndexKey.In<int>([1, 2]).ThenStartsWith("st"));
    }

    private static void Expect<TEntity>(ILatticeIndex<TEntity> index, IndexKey key)
        where TEntity : class
    {
        Action[] calls =
        [
            () => index.Find(key),
            () => index.Find(key, new LatticeFindOptions()),
            () => index.Condition(key),
            () => index.Count(key),
            () => index.Count(IndexKey.All),
            () => index.Count(IndexKey.All, index.Condition(IndexKey.All)),
        ];

        foreach (var call in calls)
        {
            Assert.Contains($"'{index.Definition.Name}'", Assert.Throws<NotSupportedException>(call).Message, StringComparison.Ordinal);
        }
    }
}
