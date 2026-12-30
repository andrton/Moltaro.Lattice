using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A probe against the rule of a position (docs/decisions/session-consistency.md, "A position names its
// leadership") on whole copies of a PostgreSQL database: a standby that lost two commits is promoted, the first store is
// led again after it, and a backup from before both is opened beside them. Masters that wrote nothing stand between.
// Each position goes through its text, as an application carries it.
public sealed class FailbackProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const string Store = "failback";

    private readonly List<(string Position, string Write)> _given = [];

    [PostgreSqlFact]
    public async Task After_a_failover_a_failback_and_a_restore_each_store_takes_the_positions_of_the_writes_it_holds_and_no_other()
    {
        var standby = CopyNamed("standby");
        var backup = CopyNamed("backup");
        try
        {
            List<string> onPrimary = [];
            await LeadAsync(database.ConnectionString, onPrimary, "a1", "a2");
            await CopyAsync(backup);
            List<string> onBackup = [.. onPrimary];
            await LeadAsync(database.ConnectionString, onPrimary);
            await LeadAsync(database.ConnectionString, onPrimary, "a3");
            await CopyAsync(standby);
            List<string> onStandby = [.. onPrimary];

            // The primary goes on with two commits the standby never receives, and the standby is promoted.
            await LeadAsync(database.ConnectionString, onPrimary, "a4", "a5");
            await LeadAsync(standby, onStandby, "b4");
            await LeadAsync(standby, onStandby);
            await LeadAsync(standby, onStandby, "b5", "b6");

            // The first store is led again as it was, and the backup is restored.
            await LeadAsync(database.ConnectionString, onPrimary);
            await LeadAsync(database.ConnectionString, onPrimary, "a6");
            await LeadAsync(backup, onBackup, "c3", "c4");

            await ExpectAsync(database.ConnectionString, onPrimary);
            await ExpectAsync(standby, onStandby);
            await ExpectAsync(backup, onBackup);
        }
        finally
        {
            await DropAsync(standby);
            await DropAsync(backup);
        }
    }

    // One master leads the store and makes the writes named, none or more.
    private async Task LeadAsync(string connectionString, List<string> held, params string[] writes)
    {
        await using var master = await LatticeDatabase.OpenAsync(Options(connectionString, Store));
        var items = master.Set("Item");
        foreach (var write in writes)
        {
            held.Add(write);
            var result = await items.InsertAsync(Item(items, held.Count, held.Count));
            _given.Add((result.Position.ToString(), write));
        }
    }

    // A master that wrote nothing yet, a child of it, and the same two once the master has written.
    private async Task ExpectAsync(string connectionString, List<string> held)
    {
        var options = Options(connectionString, Store);
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = options.DatabaseName,
            PersistenceProvider = options.PersistenceProvider,
            Schema = options.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
        });
        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = options.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
        });
        await ExpectAsync(master, held, LatticeErrorEnum.HistoryMismatch);
        await ExpectAsync(child, held, LatticeErrorEnum.HistoryMismatch, LatticeErrorEnum.SynchronizationTimeout);

        // Past every position given out, so that a sequence alone would look reached.
        var items = master.Set("Item");
        LatticePosition last = default;
        for (var product = 100; product < 100 + _given.Count; product++)
        {
            last = (await items.InsertAsync(Item(items, product, product))).Position;
        }

        await child.WaitForPositionAsync(last);
        await ExpectAsync(master, held, LatticeErrorEnum.HistoryMismatch);
        await ExpectAsync(child, held, LatticeErrorEnum.HistoryMismatch, LatticeErrorEnum.SynchronizationTimeout);
    }

    private async Task ExpectAsync(ILatticeDatabase node, List<string> held, params LatticeErrorEnum[] refusals)
    {
        foreach (var (text, write) in _given)
        {
            var failure = await Record.ExceptionAsync(() =>
                node.WaitForPositionAsync(LatticePosition.Parse(text), TimeSpan.FromMilliseconds(50)).AsTask().WaitAsync(TestWait.Bound));
            if (held.Contains(write))
            {
                Assert.True(failure is null, $"The node holds {write} and refused its position {text}: {failure?.Message}");
            }
            else
            {
                Assert.Contains(Assert.IsType<LatticeException>(failure).Error, refusals);
            }
        }
    }

    private string CopyNamed(string role)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        settings.Database = $"{settings.Database}_{role}";
        return settings.ConnectionString;
    }

    // A copy of the whole database, which no session may use meanwhile.
    private async Task CopyAsync(string connectionString)
    {
        NpgsqlConnection.ClearAllPools();
        var source = new NpgsqlConnectionStringBuilder(database.ConnectionString).Database;
        await Eventually.HoldsAsync(async token =>
        {
            try
            {
                await AdministerAsync($"CREATE DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} TEMPLATE {source}", token);
                return true;
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ObjectInUse)
            {
                return false;
            }
        }, "The database was in use all the time.");
    }

    private static Task DropAsync(string connectionString) =>
        AdministerAsync($"DROP DATABASE IF EXISTS {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)", CancellationToken.None);

    private static async Task AdministerAsync(string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlLane.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(token));
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(token);
    }
}
