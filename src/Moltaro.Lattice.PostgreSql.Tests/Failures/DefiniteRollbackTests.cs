using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// PostgreSQL rolls a group back with an error while the master still leads its store: the write is refused,
// nothing of it is stored, not even a receipt, the master stays Ready, and the next write and the same
// request again succeed. A trigger on the receipts makes the store refuse.
public sealed class DefiniteRollbackTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_group_postgresql_rolled_back_leaves_the_master_ready_and_stores_nothing()
    {
        var ids = new List<LatticeOperationId>();
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "rolled_back", capture: ids.Add)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "rolled_back", "commit");

            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Null(items.Get(Key(2)));

            await refusal.LiftAsync();
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1])).State);
            await items.InsertAsync(Item(items, 3, 3));
            var again = await items.InsertAsync(Item(items, 2, 2), ids[1]);
            Assert.Equal(ids[1], again.OperationId);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, "rolled_back"));
    }

    // The connection ends once the refusal is read, before the provider has rolled the transaction back.
    [PostgreSqlTheory]
    [InlineData("commit", Skip = StoreRefusal.EndNotMended)]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_change_refused_as_its_connection_ended_reports_Unavailable_and_the_session_makes_it_once_it_leads(string change)
    {
        var store = $"refused_{change}";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderLosses.RefusedChangeAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), change, async send =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, change);
            using var reading = refusal.WhenRead(proxy.Cut);
            try
            {
                await send();
            }
            finally
            {
                proxy.Restore();
                await refusal.LiftAsync();
            }
        });
    }
}
