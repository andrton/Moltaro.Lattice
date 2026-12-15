using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// PostgreSQL rolls a group back with an error while the master still leads its store: the write is refused,
// nothing of it is stored, not even a receipt, the master stays Ready, and the next write and the same
// request again succeed. A trigger on the receipts makes the store refuse.
public sealed class DefiniteRollbackTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task A_group_postgresql_rolled_back_leaves_the_master_ready_and_stores_nothing()
    {
        var ids = new List<LatticeOperationId>();
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "rolled_back", capture: ids.Add)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await ExecuteAsync("""
                CREATE FUNCTION public.refuse_receipt() RETURNS trigger LANGUAGE plpgsql
                    AS $$ BEGIN RAISE EXCEPTION 'refused by the test'; END $$;
                CREATE TRIGGER refuse BEFORE INSERT ON rolled_back.receipts FOR EACH ROW EXECUTE FUNCTION public.refuse_receipt()
                """);

            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Null(items.Get(Key(2)));

            await ExecuteAsync("DROP TRIGGER refuse ON rolled_back.receipts");
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1])).State);
            await items.InsertAsync(Item(items, 3, 3));
            var again = await items.InsertAsync(Item(items, 2, 2), LatticeSession.ForRetry(ids[1]));
            Assert.Equal(ids[1], again.OperationId);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, "rolled_back"));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
