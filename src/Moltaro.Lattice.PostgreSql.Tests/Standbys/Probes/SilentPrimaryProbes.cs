using System.Diagnostics;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// The first server goes silent, as after a power loss: it takes connections and answers nothing. The standby is promoted soon.
// With the connection string of the guide (docs/guide/hosting.md) and every option left out, the master goes on at the
// promoted server by itself, and every write that waited is told as done.
public sealed class SilentPrimaryProbes
{
    private const string Store = "silent_primary";

    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task A_master_with_the_settings_of_the_guide_goes_on_at_the_promoted_standby_when_the_first_server_goes_silent(int promotedAfterSeconds)
    {
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.First.ConnectionString);
        var first = new NpgsqlConnectionStringBuilder(proxy.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(pair.First.ConnectionString)
        {
            Host = $"{first.Host}:{first.Port},{pair.Second.Endpoint}",
            TargetSessionAttributes = "primary",
            Timeout = 3,
        };
        var provider = new LatticePostgreSqlProvider(connection.ConnectionString, Store);
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Blobs.Options(provider).Schema,
        };
        await using var master = await LatticeDatabase.OpenAsync(options);
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blobs.Blob(blobs, 1, 10));

        proxy.StopReceiving();
        var silent = Stopwatch.StartNew();
        PairSession.Say("the first server is silent");
        var writes = Enumerable.Range(2, 5).Select(id => blobs.InsertAsync(Blobs.Blob(blobs, id, 10)).AsTask()).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(promotedAfterSeconds));
        await pair.PromoteAsync();
        PairSession.Say($"the standby is promoted {silent.Elapsed.TotalSeconds:F1} s after that");

        var failure = await Record.ExceptionAsync(() => Task.WhenAll(writes).WaitAsync(2 * TestWait.Bound));
        var told = $"The writes were answered {silent.Elapsed.TotalSeconds:F1} s after the first server went silent, with "
            + $"{failure?.ToString() ?? "a success each"}; the master is {master.State}.";
        PairSession.Say(told);
        Assert.True(failure is null && master.State == LatticeDatabaseStateEnum.Ready, told);
        await blobs.InsertAsync(Blobs.Blob(blobs, 7, 10));
        Assert.Equal(7, await pair.Second.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts"));
    }
}
