using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A Durable master of the tests of failures, on a store of the PostgreSQL server, and the items it writes: an
// item of product p has the quantity q given.
internal static class FailureMaster
{
    public static LatticeDatabaseOptions Options(string connectionString, string store, TimeSpan? recovery = null,
        TimeSpan? interval = null, Action<LatticeOperationId>? capture = null, TimeSpan? attempt = null,
        ILatticePersistenceProvider? provider = null) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider ?? new LatticePostgreSqlProvider(connectionString, store),
            Schema = DurableSchema.Compile(),
            PersistenceRecoveryTimeout = recovery ?? TimeSpan.FromSeconds(30),
            PersistenceAttemptTimeout = attempt ?? new LatticeDatabaseOptions().PersistenceAttemptTimeout,
            LeadershipCheckInterval = interval ?? TimeSpan.FromDays(1),
            OperationSubmitting = capture,
        };

    public static LatticeRecord Item(ILatticeSet items, int product, int quantity) => new(items.EntityType)
    {
        ["Warehouse"] = 1,
        ["Product"] = product,
        ["Quantity"] = quantity,
    };

    public static PrimaryKey Key(int product) => PrimaryKey.Create(1, product);

    // The items of the store as a reopened master loads them, by product.
    public static async Task<Dictionary<int, int>> StoredAsync(string connectionString, string store)
    {
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
        });
        return master.Set("Item").Enumerate().ToDictionary(item => item.Get<int>("Product"), item => item.Get<int>("Quantity"));
    }
}
