using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Declaration;

// The engine does not build an index over members: a database whose schema has one is refused as a whole at its open, and never
// opens with an index that finds nothing.
public sealed class NotOpenedYetTests
{
    [Fact]
    public async Task Database_whose_schema_has_an_index_over_members_does_not_open_and_names_the_index()
    {
        await using var database = TestDatabases.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = CatalogSchema.Schema,
        });

        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => database.OpenAsync().AsTask());

        Assert.Contains("ByBarcode", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Product", refused.Message, StringComparison.Ordinal);
    }
}
