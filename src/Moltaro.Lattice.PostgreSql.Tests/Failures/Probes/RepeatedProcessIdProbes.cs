using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// After a restart the server gives the process ID of the session's old connection to somebody else, who holds the store as an
// instance that is opening it does. The session is in doubt for as long as that lasts, and ends nobody.
public sealed class RepeatedProcessIdProbes
{
    private const string Store = "repeated_process";
    private const int Restarts = 5;

    [PostgreSqlFact]
    public async Task A_session_does_not_end_the_process_of_another_client_that_has_the_ID_of_its_own_earlier_one()
    {
        await using var server = await PostgreSqlContainer.StartAsync();

        // The IDs go on from the start of the server, so those of a restarted one come to the ID of the session.
        for (var made = 0; made < 100; made++)
        {
            await using var connection = await ConnectedAsync(server);
        }

        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(server.ConnectionString, Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            var own = await server.AskAsync<int>(PostgreSqlDatabase.StoreLockBackend.Replace("$1", $"'{Store}'", StringComparison.Ordinal));
            await using var stranger = await WithProcessIdAsync(server, own);
            Assert.True(await AskAsync<bool>(stranger, $"SELECT pg_try_advisory_lock({PostgreSqlDatabase.StoreLockKey}, to_regnamespace('{Store}')::oid::integer)"));

            for (var question = 0; question < 5; question++)
            {
                var told = await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(token).AsTask());
                Assert.True(told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome }, $"Question {question} was told {told?.ToString() ?? "an answer"}.");
            }

            Assert.Equal(own, await AskAsync<int>(stranger, "SELECT pg_backend_pid()"));
            await AskAsync<bool>(stranger, $"SELECT pg_advisory_unlock({PostgreSqlDatabase.StoreLockKey}, to_regnamespace('{Store}')::oid::integer)");
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await CommitAsync(session, 2, token);
            Assert.Equal(own, await AskAsync<int>(stranger, "SELECT pg_backend_pid()"));
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // A connection of the restarted server whose process has the ID given. A process of the server itself can take that ID.
    private static async Task<NpgsqlConnection> WithProcessIdAsync(PostgreSqlContainer server, int process)
    {
        var last = 0;
        for (var restart = 0; restart < Restarts; restart++)
        {
            await server.RestartAsync();
            for (last = 0; last < process;)
            {
                var connection = await ConnectedAsync(server);
                last = connection.ProcessID;
                if (last == process)
                {
                    return connection;
                }

                await connection.DisposeAsync();
            }
        }

        throw new InvalidOperationException($"After {Restarts} restarts no client got the process ID {process}; the last one got {last}.");
    }

    private static async Task<NpgsqlConnection> ConnectedAsync(PostgreSqlContainer server)
    {
        var connection = new NpgsqlConnection(server.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection;
    }

    private static async Task<T> AskAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, byte write, CancellationToken token) =>
        Assert.Equal((ulong)write, await session.CommitAsync(write - 1UL, write, new[] { write },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));
}
