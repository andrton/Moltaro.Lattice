using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// This states what happens today, not a promise. The driver's cancel request for a call whose token fired can reach the server
// after that call has ended well, and then refuses an innocent write, the next one on the same connection. That is a weakness:
// once a late cancel no longer reaches a later call, this test is to change on purpose. The proxy holds the request, and a
// lock on the receipts holds each commit.
public sealed class LateCancelProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const string Store = "late_cancel";

    // The driver waits this long for the end of its cancel request, and the call with it: far above what a commit takes.
    private const int CancelSeconds = 10;

    [PostgreSqlFact]
    public async Task A_write_that_meets_the_late_cancel_of_an_earlier_call_is_refused_and_not_stored_and_the_next_one_is_stored()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);

        // Encrypted, the held connection would wait for the answer to its negotiation and never send the cancel request.
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            Timeout = CancelSeconds,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        }.ConnectionString;
        var provider = new WitnessProvider(new LatticePostgreSqlProvider(connection, Store), () => proxy.Forwarded,
            TestWait.Bound, TestWait.Bound, database.ConnectionString, Store);

        await using (var master = await LatticeDatabase.OpenAsync(Options(connection, Store, attempt: TestWait.Bound, provider: provider)))
        {
            var items = master.Set("Item");
            var leader = await database.LeadershipBackendAsync(Store);
            await using var gate = new NpgsqlConnection(database.ConnectionString);
            await gate.OpenAsync();

            // The cancel of an administrator refuses a write too. It is told from a late one only before a token has fired on
            // the connection.
            var administered = await HeldInsertAsync(1);
            await ExecuteAsync($"SELECT pg_cancel_backend({leader.Pid})");
            Assert.False(provider.MetLateCancel(await RefusedAsync(administered)));

            var fired = await HeldInsertAsync(2);
            proxy.HoldNew();
            provider.FireTokens();
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await ExecuteAsync("ROLLBACK");
            await fired;

            var behind = await HeldInsertAsync(3);
            await proxy.ReleaseAsync();
            Assert.True(provider.MetLateCancel(await RefusedAsync(behind)));

            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            await items.InsertAsync(Item(items, 4, 4));
            Assert.Equal(leader, await database.LeadershipBackendAsync(Store));
            Assert.Empty(provider.Violations);

            // A write whose group waits in the store for the lock. The task is wrapped, so that awaiting this does not await it.
            async Task<Task> HeldInsertAsync(int product)
            {
                await ExecuteAsync($"BEGIN; LOCK TABLE {Store}.receipts IN SHARE MODE");
                var insert = items.InsertAsync(Item(items, product, product)).AsTask();
                await using var blocked = new NpgsqlCommand($"SELECT pg_backend_pid() = ANY(pg_blocking_pids({leader.Pid}))", gate);
                await Eventually.HoldsAsync(async token => await blocked.ExecuteScalarAsync(token) is true, "The commit did not wait for the lock.");
                return insert;
            }

            // The write is told while the lock still holds its group, so that only the cancel can have ended it.
            async Task<Exception> RefusedAsync(Task insert)
            {
                var told = await Assert.ThrowsAsync<LatticeException>(() => insert.WaitAsync(TestWait.Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, told.Error);
                Assert.Equal(PostgresErrorCodes.QueryCanceled, (told.InnerException?.InnerException as PostgresException)?.SqlState);
                await ExecuteAsync("ROLLBACK");
                return told;
            }

            async Task ExecuteAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, gate);
                await command.ExecuteNonQueryAsync();
            }
        }

        Assert.Equal([2, 4], (await StoredAsync(database.ConnectionString, Store)).Keys.Order());
    }
}
