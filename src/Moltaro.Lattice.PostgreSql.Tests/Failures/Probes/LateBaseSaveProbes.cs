using System.Buffers;
using System.Net.Sockets;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes of the order of base transactions against the provider contract (ILatticePersistenceSession.SaveBaseAsync):
// a save that follows one reported IndeterminateOutcome waits until that transaction can no longer commit, so a
// removal never misses a row an earlier save commits afterwards. The earlier save here is one whose request the
// network delivers late, after the client gave up on it. Through the engine, a checkpoint whose save arrives late
// must not bring back an entity deleted after it.
public sealed class LateBaseSaveProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const string Application = "lattice_late_base_save";

    [PostgreSqlFact]
    public async Task A_save_the_server_receives_after_the_client_gave_up_never_commits_after_a_later_removal_of_its_row()
    {
        var addressed = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = Application }.ConnectionString;
        await using var proxy = new NetworkProxy(addressed);
        var provider = new LatticePostgreSqlProvider(proxy.ConnectionString, "late_save");
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);
        try
        {
            await session.CommitAsync(0, 2, new byte[] { 1 },
                new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, new[] { Root(1, 1, 10) }, ProgressReports.Ignored, token);
            var maintenance = await MaintenanceBackendAsync(token);

            // The checkpoint saves root 2; its request is held in the network and the attempt gives up.
            proxy.Stall();
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var late = session.SaveBaseAsync(default, new[] { Root(2, 2, 20) }, ProgressReports.Ignored, attempt.Token).AsTask();
                await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The proxy held no request of the save.");
                await attempt.CancelAsync();
                var failure = await Assert.ThrowsAnyAsync<Exception>(() => late);
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(failure).Error);
            }

            // Root 2 is deleted since: the next checkpoint removes its row and moves the base past the delete.
            proxy.Restore();
            await session.SaveBaseAsync(new long[] { 2 }, default, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(2, new byte[] { 2 }, token);

            // The held request arrives, followed by the end of its connection.
            await proxy.ReleaseAsync();
            await GoneAsync(maintenance, token);

            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        }
        finally
        {
            await session.CloseAsync(token);
        }
    }

    [PostgreSqlFact]
    public async Task An_entity_deleted_after_a_checkpoint_whose_save_arrives_late_stays_deleted_after_reopen()
    {
        var addressed = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = Application }.ConnectionString;
        await using var proxy = new NetworkProxy(addressed);
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var master = Master(proxy, "late_checkpoint");
        await using (master)
        {
            await master.OpenAsync();
            var items = master.Set("Item");
            await items.InsertAsync(FailureMaster.Item(items, 1, 1));
            await master.CheckpointAsync(token);
            await items.InsertAsync(FailureMaster.Item(items, 2, 2));
            var maintenance = await MaintenanceBackendAsync(token);

            // The checkpoint that saves item 2 is held in the network on the connection for the base, and gives up. It
            // gives up when its request is held, not by the attempt timeout, which would bound every other call as well.
            proxy.StallLast();
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var late = master.CheckpointAsync(attempt.Token);
                await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The proxy held no request of the save.");
                await attempt.CancelAsync();
                await Assert.ThrowsAnyAsync<Exception>(() => late);
            }

            proxy.Restore();

            // Item 2 is deleted; the next checkpoint removes its row and moves the base past the delete.
            await items.DeleteAsync(FailureMaster.Key(2), token);
            await master.CheckpointAsync(token);

            // The held save arrives, followed by the end of its connection.
            await proxy.ReleaseAsync();
            await GoneAsync(maintenance, token);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await FailureMaster.StoredAsync(database.ConnectionString, "late_checkpoint"));
    }

    // A client that speaks no PostgreSQL connects to the proxy after the connection for the base, and sends its first
    // bytes once the stall is set. The stall still holds the save of the checkpoint, so the checkpoint gives up when it
    // is cancelled.
    [PostgreSqlFact]
    public async Task The_stall_holds_the_save_of_a_checkpoint_also_when_a_stranger_reached_the_proxy_after_the_connection_for_the_base()
    {
        var addressed = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = Application }.ConnectionString;
        await using var proxy = new NetworkProxy(addressed);
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        await using var master = Master(proxy, "late_checkpoint_stranger");
        await master.OpenAsync();
        var items = master.Set("Item");
        await items.InsertAsync(FailureMaster.Item(items, 1, 1));
        await master.CheckpointAsync(token);
        await items.InsertAsync(FailureMaster.Item(items, 2, 2));

        var proxied = new NpgsqlConnectionStringBuilder(proxy.ConnectionString);
        var connections = proxy.Connections;
        using var stranger = new TcpClient();
        await SystemPort.AskAsync(() => stranger.ConnectAsync(proxied.Host!, proxied.Port, token).AsTask());
        await Eventually.HoldsAsync(() => proxy.Connections > connections, "The stranger did not reach the proxy.");

        proxy.StallLast();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var late = master.CheckpointAsync(attempt.Token);
        await Eventually.HoldsAsync(() => late.IsCompleted || proxy.HeldBytes > 0, "The checkpoint neither ended nor sent a request the proxy held.");

        // The magic that begins every frame of the replication transport, as the Hello of a child.
        await stranger.GetStream().WriteAsync("LATT"u8.ToArray(), token);
        await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The proxy held no request of the save.");
        await attempt.CancelAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => late);
    }

    private static EngineDatabase Master(NetworkProxy proxy, string schemaName) =>
        EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new LatticePostgreSqlProvider(proxy.ConnectionString, schemaName),
            Schema = DurableSchema.Compile(),
            PersistenceAttemptTimeout = TestWait.Bound,
            LeadershipCheckInterval = TimeSpan.FromDays(1),
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });

    private static LatticeSavedRoot Root(byte key, long rootId, byte image) =>
        new(1, new[] { key }, rootId, new ReadOnlySequence<byte>(new[] { image }));

    // The backend of the session's connection for the base: of this application, and not the holder of the leadership.
    private async Task<int> MaintenanceBackendAsync(CancellationToken token)
    {
        await using var connection = await ConnectAsync(token);
        await using var find = new NpgsqlCommand("""
            SELECT pid FROM pg_stat_activity WHERE application_name = $1 AND datname = current_database()
                AND pid NOT IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND granted)
            """, connection);
        find.Parameters.AddWithValue(Application);
        var pids = new List<int>();
        await using (var reader = await find.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                pids.Add(reader.GetInt32(0));
            }
        }

        return Assert.Single(pids);
    }

    private async Task GoneAsync(int pid, CancellationToken token)
    {
        await using var connection = await ConnectAsync(token);
        await using var alive = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = $1)", connection);
        alive.Parameters.AddWithValue(pid);
        await Eventually.HoldsAsync(async limit => await alive.ExecuteScalarAsync(limit) is not true,
            $"The backend {pid} of the connection for the base did not end.");
    }

    private async Task<NpgsqlConnection> ConnectAsync(CancellationToken token)
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(token));
        return connection;
    }
}
