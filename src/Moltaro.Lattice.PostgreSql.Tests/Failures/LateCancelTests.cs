using Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The driver answers the token of a call with a cancel request on a connection of its own, which can reach the server after
// that call has ended. It changes the outcome of no later call. The proxy holds the request, and a lock on the receipts holds
// each call while it runs on the server, where a cancel meets it.
public sealed class LateCancelTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The driver waits this long for the end of its cancel request, and the call with it: far above what a commit takes.
    private const int CancelSeconds = 5;

    [PostgreSqlFact]
    public async Task A_write_during_which_the_cancel_of_an_earlier_write_arrives_is_stored()
    {
        const string Store = "write_behind";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = ConnectionString(proxy);
        var provider = new WitnessProvider(new LatticePostgreSqlProvider(connection, Store), () => proxy.Forwarded,
            TestWait.Bound, TestWait.Bound, database.ConnectionString, Store);

        await using (var master = await LatticeDatabase.OpenAsync(Options(connection, Store, attempt: TestWait.Bound, provider: provider)))
        {
            var items = master.Set("Item");
            await using var gate = await GateAsync();

            // The task of a write is wrapped, so that awaiting this does not await it.
            async Task<Task> HeldInsertAsync(int product)
            {
                await HoldAsync(gate, Store);
                var insert = items.InsertAsync(Item(items, product, product)).AsTask();
                await UntilHeldAsync(gate);
                return insert;
            }

            var fired = await HeldInsertAsync(1);
            proxy.HoldNext();
            provider.FireTokens();
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await ExecuteAsync(gate, "ROLLBACK");
            await fired;

            var behind = await HeldInsertAsync(2);
            await proxy.ReleaseNextAsync();
            await ExecuteAsync(gate, "ROLLBACK");
            await behind;

            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Empty(provider.Violations);
        }

        Assert.Equal([1, 2], (await StoredAsync(database.ConnectionString, Store)).Keys.Order());
    }

    // A lookup changes nothing, and its cancel can come as late.
    [PostgreSqlFact]
    public async Task A_commit_during_which_the_cancel_of_an_earlier_lookup_arrives_succeeds()
    {
        const string Store = "commit_behind";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var gate = await GateAsync();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(ConnectionString(proxy), Store), async (session, token) =>
        {
            var admission = ProviderWrites.Admission(1);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            await HoldAsync(gate, Store);
            var lookup = session.FindReceiptAsync(admission.OperationId, attempt.Token).AsTask();
            await UntilHeldAsync(gate);
            proxy.HoldNext();
            var cancelling = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await ExecuteAsync(gate, "ROLLBACK");

            // However it ended, the session leads after it.
            await Record.ExceptionAsync(() => lookup);
            await cancelling;
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            await HoldAsync(gate, Store);
            var commit = session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(admission) }, ProgressReports.Ignored, token).AsTask();
            await UntilHeldAsync(gate);
            await proxy.ReleaseNextAsync();
            await ExecuteAsync(gate, "ROLLBACK");

            Assert.Equal(1UL, await commit);
            Assert.NotNull(await session.FindReceiptAsync(admission.OperationId, token));
        }, create: true);
    }

    // Encrypted, the held connection would wait for the answer to its negotiation and never send the cancel request.
    private static string ConnectionString(NetworkProxy proxy) => new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
    {
        Timeout = CancelSeconds,
        SslMode = SslMode.Disable,
        GssEncryptionMode = GssEncryptionMode.Disable,
    }.ConnectionString;

    private async Task<NpgsqlConnection> GateAsync()
    {
        var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        return gate;
    }

    // From now until a ROLLBACK every read and write of the receipts waits for the gate.
    private static Task HoldAsync(NpgsqlConnection gate, string store) =>
        ExecuteAsync(gate, $"BEGIN; LOCK TABLE {store}.receipts IN ACCESS EXCLUSIVE MODE");

    private static async Task UntilHeldAsync(NpgsqlConnection gate)
    {
        await using var held = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid)))", gate);
        await Eventually.HoldsAsync(async token => await held.ExecuteScalarAsync(token) is true, "The call did not wait for the lock.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection gate, string sql)
    {
        await using var command = new NpgsqlCommand(sql, gate);
        await command.ExecuteNonQueryAsync();
    }
}
