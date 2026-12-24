using System.Security.Cryptography;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Options;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The name of a Durable store, the same for every provider, each scenario on fresh stores: a store keeps the
// LatticeDatabaseOptions.DatabaseName it was created with. An open under another name is refused with
// InvalidConfiguration, both names in the message, and leaves the store as it was and free for a master of its
// name. A stored name outside the rule makes the catalog unreadable. The catalog is read and installed through the
// provider's own open, which takes it as bytes.
internal static class DurableNaming
{
    // In the catalog the field of the name (DatabaseNames.Field) follows the version (4 bytes), the database
    // identity (16) and the history (8); the saved schema follows it, and a SHA-256 digest of everything before
    // it ends the catalog.
    public const int NameOffset = 28;

    private const int Digest = SHA256.HashSizeInBytes;

    public static async Task SameNameAsync(ILatticePersistenceProvider provider, string databaseName)
    {
        var position = await CreateAsync(provider, databaseName);

        await using var reopened = await OpenAsync(provider, databaseName, schema: null);

        ExpectItems(reopened, position);
    }

    // The name crosses the catalog unchanged: a master of that name reopens the store, which holds the field of the
    // name in the form the handshake carries it.
    public static async Task NameRoundTripAsync(ILatticePersistenceProvider provider, string databaseName)
    {
        await SameNameAsync(provider, databaseName);

        Assert.Equal(DatabaseNames.Field(databaseName), NameFieldOf(await CatalogAsync(provider)));
    }

    public static Task OtherNameAsync(ILatticePersistenceProvider provider, string stored, string opening, bool withSchema) =>
        RefusedForTheNameAsync(provider, stored, opening, withSchema ? DurableSchema.Compile() : null);

    // The name is read before the schema: an open under another name with another schema is refused for the name.
    public static Task OtherNameAndSchemaAsync(ILatticePersistenceProvider provider) =>
        RefusedForTheNameAsync(provider, TestOptions.DatabaseName, DatabaseNames.Other, DurableSchema.Compile(quantity: "Int64"));

    private static async Task RefusedForTheNameAsync(ILatticePersistenceProvider provider, string stored, string opening, LatticeSchema? schema)
    {
        var position = await CreateAsync(provider, stored);
        var catalog = await CatalogAsync(provider);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => OpenAsync(provider, opening, schema));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        DatabaseNames.ExpectBoth(failure.Message, stored, opening);
        Assert.Equal(catalog, await CatalogAsync(provider));
        await using var reopened = await OpenAsync(provider, stored, schema: null);
        ExpectItems(reopened, position);
    }

    // The stores are fresh and distinct, one for each name given.
    public static async Task NameFieldOutsideTheRuleAsync(Func<string, ILatticePersistenceProvider> stores, string field)
    {
        var created = stores("created");
        await CreateAsync(created, TestOptions.DatabaseName);
        var catalog = await CatalogAsync(created);
        Assert.Equal(DatabaseNames.Field(TestOptions.DatabaseName), NameFieldOf(catalog));
        var damaged = await RefusedAsync(stores("damaged"), catalog[..^1]);
        var body = catalog[..^Digest];
        DatabaseNames.FieldOutsideTheRule(field).CopyTo(body, NameOffset);

        var failure = await RefusedAsync(stores("outside"), [.. body, .. SHA256.HashData(body)]);

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(damaged.Message, failure.Message);
    }

    public static byte[] NameFieldOf(byte[] catalog) => catalog[NameOffset..(NameOffset + DatabaseNames.FieldSize)];

    // A master of the name given creates the store and writes three items to it; the position of the last.
    private static async Task<LatticePosition> CreateAsync(ILatticePersistenceProvider provider, string databaseName)
    {
        await using var master = await OpenAsync(provider, databaseName, DurableSchema.Compile());
        var items = master.Set("Item");

        for (var product = 1; product <= 3; product++)
        {
            await items.InsertAsync(new LatticeRecord(items.EntityType) { ["Warehouse"] = 1, ["Product"] = product, ["Quantity"] = product });
        }

        return master.Position;
    }

    private static void ExpectItems(ILatticeDatabase master, LatticePosition position)
    {
        Assert.Equal(position, master.Position);
        Assert.Equal(new[] { 1, 2, 3 }, master.Set("Item").Enumerate().Select(item => item.Get<int>("Quantity")).Order());
    }

    // A master of the name of the tests opens a store installed with the catalog given; the open fails and leaves
    // the catalog as it was.
    private static async Task<LatticeException> RefusedAsync(ILatticePersistenceProvider store, byte[] catalog)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var installed = await store.OpenAsync(catalog, AnyCatalog.Accepted, 0, limit.Token);
        await installed.CloseAsync(limit.Token);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => OpenAsync(store, TestOptions.DatabaseName, DurableSchema.Compile()));

        Assert.Equal(catalog, await CatalogAsync(store));
        return failure;
    }

    private static async Task<byte[]> CatalogAsync(ILatticePersistenceProvider provider)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var session = await provider.OpenAsync(null, AnyCatalog.Accepted, 0, limit.Token);
        try
        {
            return session.Catalog.ToArray();
        }
        finally
        {
            await session.CloseAsync(limit.Token);
        }
    }

    private static Task<ILatticeDatabase> OpenAsync(ILatticePersistenceProvider provider, string databaseName, LatticeSchema? schema) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceProvider = provider,
            Schema = schema,
            OpenTimeout = TestWait.Bound,
        }).AsTask().WaitAsync(TestWait.Bound);
}
