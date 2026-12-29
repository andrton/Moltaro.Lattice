using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys;

// Two PostgreSQL servers of a test: the first, and a standby that streams from it. No commit waits for the standby until the
// first server is told to require it. A promotion uses the pair up: each server then has a history of its own.
internal sealed class StreamingPair : IAsyncDisposable
{
    // The application name under which the standby receives; synchronous_standby_names knows it by this name.
    public const string StandbyName = "standby";

    // Where the standby receives from, while it is told not to.
    private string? _source;

    private StreamingPair(PostgreSqlContainer first, PostgreSqlContainer second)
    {
        First = first;
        Second = second;
    }

    public PostgreSqlContainer First { get; }

    public PostgreSqlContainer Second { get; }

    public static async Task<StreamingPair> StartAsync()
    {
        var first = await PostgreSqlContainer.StartAsync(ownNetwork: true);
        PostgreSqlContainer? second = null;
        try
        {
            second = await first.StartStandbyAsync(StandbyName);
            var pair = new StreamingPair(first, second);
            await pair.UntilStreamingAsync();
            return pair;
        }
        catch
        {
            await RemoveAsync(first, second);
            throw;
        }
    }

    // Of both servers: a connection goes to the first that answers or, when it has to be the primary, to the first that is
    // not in recovery. The connection string of one server is its own.
    public string ConnectionString(bool primary) => new NpgsqlConnectionStringBuilder(First.ConnectionString)
    {
        Host = $"{First.Endpoint},{Second.Endpoint}",
        TargetSessionAttributes = primary ? "primary" : null
    }.ConnectionString;

    // Makes every later commit of the first server wait for the standby of that name, which nobody may have, or for none when
    // the name is empty. A commit goes by a flag that the checkpointer sets once it has loaded the configuration, which it
    // does before it makes the checkpoint asked for here. The standby was copied earlier and requires none once promoted.
    public async Task RequireAsync(string standbyName)
    {
        await First.ExecuteAsync($"ALTER SYSTEM SET synchronous_standby_names = '{standbyName}'");
        await First.ReloadAsync();
        await First.ExecuteAsync("CHECKPOINT");
    }

    // Until the first server says that the standby streams and is the one its commits wait for.
    public Task UntilSynchronousAsync() => UntilStreamingAsync("AND sync_state = 'sync'");

    // The standby ends its connection to the first server, which runs on, and keeps what it has received.
    public async Task StopReceivingAsync()
    {
        _source = await Second.AskAsync<string>("SHOW primary_conninfo");
        await ReceiveFromAsync("");
        await Eventually.HoldsAsync(async _ => !await Second.AskAsync<bool>("SELECT EXISTS (SELECT FROM pg_stat_wal_receiver)"),
            "The standby did not stop receiving.");
    }

    public async Task StartReceivingAsync()
    {
        await ReceiveFromAsync(_source!);
        await UntilStreamingAsync();
    }

    // The standby goes on receiving and storing, which is what a synchronous commit waits for, and applies nothing: a query
    // there does not see what came later.
    public async Task HoldReplayAsync()
    {
        await Second.ExecuteAsync("SELECT pg_wal_replay_pause()");
        await Eventually.HoldsAsync(_ => Second.AskAsync<bool>("SELECT pg_get_wal_replay_pause_state() = 'paused'"),
            "The standby did not stop its replay.");
    }

    public Task ReleaseReplayAsync() => Second.ExecuteAsync("SELECT pg_wal_replay_resume()");

    // Returns once the second server accepts writes. It first replays everything it has received, also when its replay is held.
    public async Task PromoteAsync() =>
        Assert.True(await Second.AskAsync<bool>($"SELECT pg_promote(true, {(int)TestWait.Bound.TotalSeconds})"), "The standby was not promoted.");

    public ValueTask DisposeAsync() => RemoveAsync(First, Second);

    private async Task ReceiveFromAsync(string source)
    {
        await Second.ExecuteAsync($"ALTER SYSTEM SET primary_conninfo = '{source}'");
        await Second.ReloadAsync();
    }

    private Task UntilStreamingAsync(string condition = "") => Eventually.HoldsAsync(_ => First.AskAsync<bool>($"""
        SELECT EXISTS (SELECT FROM pg_stat_replication
            WHERE application_name = '{StandbyName}' AND state = 'streaming' {condition})
        """), $"The first server did not say that the standby streams from it {condition}.");

    // The network belongs to the first server and goes with it, once the second has left it.
    private static async ValueTask RemoveAsync(PostgreSqlContainer first, PostgreSqlContainer? second)
    {
        try
        {
            if (second is not null)
            {
                await second.DisposeAsync();
            }
        }
        finally
        {
            await first.DisposeAsync();
        }
    }
}
