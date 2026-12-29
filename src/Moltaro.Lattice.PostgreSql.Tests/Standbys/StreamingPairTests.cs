using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys;

// The pair does what the tests that use it rely on. One test, since each pair costs seconds.
public sealed class StreamingPairTests
{
    [PostgreSqlFact]
    public async Task A_commit_waits_until_the_required_standby_has_it_and_is_there_after_the_promotion()
    {
        await using var pair = await StreamingPair.StartAsync();
        await pair.First.ExecuteAsync("CREATE TABLE written (number integer)");
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();

        await pair.StopReceivingAsync();
        await WaitsUntilAsync(pair, 1, pair.StartReceivingAsync);
        await Eventually.HoldsAsync(async _ => await CountAsync(pair.Second) == 1, "The standby did not replay the commit.");

        await pair.RequireAsync("nobody");
        await WaitsUntilAsync(pair, 2, () => pair.RequireAsync(""));
        await Eventually.HoldsAsync(async _ => await CountAsync(pair.Second) == 2, "The standby did not replay the commit.");
        Assert.Equal(pair.First.Endpoint.Port, await PortAsync(pair.ConnectionString(primary: false)));

        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await pair.HoldReplayAsync();
        await WriteAsync(pair.First, 3);
        Assert.Equal(2, await CountAsync(pair.Second));

        await pair.First.KillAsync();
        await pair.PromoteAsync();
        Assert.Equal(3, await CountAsync(pair.Second));
        await WriteAsync(pair.Second, 4);
        Assert.Equal(pair.Second.Endpoint.Port, await PortAsync(pair.ConnectionString(primary: true)));

        var before = pair.First.ConnectionString;
        await pair.First.StartAgainAsync();
        Assert.Equal(before, pair.First.ConnectionString);
        Assert.Equal(3, await CountAsync(pair.First));
    }

    // The commit waits until the release. Every commit waits for a moment while a synchronous standby answers, so this one has
    // to be seen waiting while there is none.
    private static async Task WaitsUntilAsync(StreamingPair pair, int number, Func<Task> release)
    {
        var commit = WriteAsync(pair.First, number);
        try
        {
            await Eventually.HoldsAsync(_ => pair.First.AskAsync<bool>("""
                SELECT EXISTS (SELECT FROM pg_stat_activity WHERE wait_event = 'SyncRep')
                    AND NOT EXISTS (SELECT FROM pg_stat_replication WHERE sync_state = 'sync')
                """), "The commit did not wait without a synchronous standby.");
        }
        finally
        {
            await release();
            await commit;
        }
    }

    private static Task WriteAsync(PostgreSqlContainer server, int number) =>
        server.ExecuteAsync($"INSERT INTO written VALUES ({number})");

    private static Task<long> CountAsync(PostgreSqlContainer server) => server.AskAsync<long>("SELECT count(*) FROM written");

    // The port of the server that a connection of the string reaches.
    private static async Task<int> PortAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection.Port;
    }
}
