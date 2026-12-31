using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A master and its real store when the path of its connection goes silent in the middle of a write. Over TLS the driver returns
// from that call only when the system gives the connection up, which the test decides. The times are short; those of the
// defaults are held by the runs in Probes.
[Collection<EncryptedServerCollection>]
public sealed class HangingWriteTests(EncryptedServer encrypted)
{
    private const int Small = Transfer.LargeGroupBytes / 2;
    private const int Large = 2 * Transfer.LargeGroupBytes;

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    [PostgreSqlTheory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public async Task A_write_whose_connection_goes_silent_is_sent_again_over_a_new_one_and_stored_once(int bytes, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"again_{bytes}_{tls}".ToLowerInvariant();
        var provider = new AttemptProvider(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store));
        await using (var master = await LatticeDatabase.OpenAsync(Blobs.Options(provider, Attempt, recovery: TestWait.Bound)))
        await using (new CutAtTheEnd(proxy))
        {
            var blobs = master.Set("Blob");
            var silent = SilenceAt(proxy, bytes / 4, () => { });
            var write = blobs.InsertAsync(Blobs.Blob(blobs, 1, bytes)).AsTask();
            await silent.WaitAsync(TestWait.Bound);

            // The server notices that its client is gone, as its keepalives do on a silent path.
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, store));
            Assert.Null(await Eventually.EndsAsync(write));

            // A machine that stands still for an attempt makes the master send it once more.
            Assert.True(provider.Commits >= 2, $"The write was sent {provider.Commits} times.");
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

            // The first call returns now, and nothing comes of it.
            proxy.CutSilent();
            Assert.Null(await Eventually.EndsAsync(blobs.InsertAsync(Blobs.Blob(blobs, 2, 1)).AsTask()));
            Assert.Null(await Eventually.EndsAsync(OwnThread.Run(() => master.CloseAsync())));
        }

        Assert.Equal(2L, await server.AskAsync<long>($"SELECT count(*) FROM {store}.receipts"));
    }

    [PostgreSqlTheory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public async Task A_master_whose_store_is_gone_while_a_write_hangs_ends_every_write_answers_nothing_and_closes(int bytes, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"lost_{bytes}_{tls}".ToLowerInvariant();
        var provider = new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store);
        await using var master = await LatticeDatabase.OpenAsync(Blobs.Options(provider, Attempt, recovery: Attempt));
        await using var end = new CutAtTheEnd(proxy);
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blobs.Blob(blobs, 1, 1));
        var silent = SilenceAt(proxy, bytes / 4, proxy.Refuse);
        var write = blobs.InsertAsync(Blobs.Blob(blobs, 2, bytes)).AsTask();
        await silent.WaitAsync(TestWait.Bound);
        var behind = blobs.InsertAsync(Blobs.Blob(blobs, 3, 1)).AsTask();

        ExpectError(LatticeErrorEnum.IndeterminateOutcome, await Eventually.EndsAsync(write));
        ExpectError(LatticeErrorEnum.Unavailable, await Eventually.EndsAsync(behind));
        await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, () => $"The master is {master.State}.");
        Assert.Throws<LatticeException>(() => blobs.Get(1L));
        Assert.Null(await Eventually.EndsAsync(OwnThread.Run(() => master.CloseAsync())));

        // The store is there again, and the call of the closed master is still out.
        proxy.Restore();
        await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, store);
        await using var next = await LatticeDatabase.OpenAsync(Blobs.Options(new LatticePostgreSqlProvider(server.ConnectionString, store)));
        Assert.Equal([1L], next.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")));
    }

    // The connection of the master goes silent once so many bytes have passed, and the action runs then.
    private static Task SilenceAt(NetworkProxy proxy, int bytes, Action then)
    {
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AtByte(bytes, () =>
        {
            proxy.SilenceLast();
            then();
            silent.SetResult();
        });
        return silent.Task;
    }

    // Before the master is disposed: one that still waits for the call would not end.
    private sealed class CutAtTheEnd(NetworkProxy proxy) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            proxy.CutSilent();
            return ValueTask.CompletedTask;
        }
    }

    private static void ExpectError(LatticeErrorEnum error, Exception? told) =>
        Assert.True(told is LatticeException refusal && refusal.Error == error, $"The write was told {told?.ToString() ?? "a success"}, not {error}.");
}
