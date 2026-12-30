using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A publication that fails after PostgreSQL confirmed the commit (Q09.2, instance recovery after committed
// publication failure): the master faults and stops serving, its checkpoint saves nothing more, and after a
// close and a reopen the write appears exactly once.
public sealed class PublicationFailureTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_publication_that_fails_after_a_confirmed_commit_faults_the_master_and_the_write_appears_once_after_reopen()
    {
        var ids = new List<LatticeOperationId>();
        var options = Options(database.ConnectionString, "unpublished", capture: ids.Add);
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = options.PersistenceProvider,
            Schema = options.Schema,
            OperationSubmitting = options.OperationSubmitting,
            CheckpointJournalBytes = 1,
        }, new EngineTestInputs());
        await using (master)
        {
            await master.OpenAsync();
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            master.ArmFault(EngineFaultPointEnum.DuringPublication);
            var failed = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failed.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => items.Get(Key(1))).Error);
        }

        // The checkpoint never saved the write it could not publish.
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await SystemPort.AskAsync(() => connection.OpenAsync());
            await using var saved = new NpgsqlCommand("""
                SELECT (SELECT sequence FROM unpublished.base_position), (SELECT count(*) FROM unpublished.base),
                    (SELECT count(*) FROM unpublished.journal WHERE operation_id = $1)
                """, connection);
            saved.Parameters.AddWithValue(ids[1].ToString());
            await using var row = await saved.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.InRange(row.GetDecimal(0), 0m, 1m);
            Assert.InRange(row.GetInt64(1), 0L, 1L);
            Assert.Equal(1L, row.GetInt64(2));
        }

        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider("unpublished"),
        });
        Assert.Equal(LatticeOperationStateEnum.Committed, (await reopened.GetOperationStatusAsync(ids[1])).State);
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 },
            reopened.Set("Item").Enumerate().ToDictionary(item => item.Get<int>("Product"), item => item.Get<int>("Quantity")));
    }
}
