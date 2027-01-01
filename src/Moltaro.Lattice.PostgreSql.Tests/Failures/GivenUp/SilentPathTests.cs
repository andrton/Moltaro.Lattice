using Moltaro.Lattice.Engine;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The whole path to the real store goes silent at each part of what the server sends during an open or a close, in turn. The
// call ends at its deadline because the provider returns at its token: the clock of the master passes that deadline and no
// attempt, so the engine gives nothing up, and the driver has ten minutes for its cancel request.
[Collection<EncryptedServerCollection>]
public sealed class SilentPathTests(EncryptedServer encrypted)
{
    // The server sends one of them in several parts.
    private const int Piece = 100 * 1024;

    private static readonly TimeSpan OpenTimeout = new LatticeDatabaseOptions().OpenTimeout;

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_open_ends_at_its_deadline_wherever_its_path_goes_silent_and_the_next_one_leads(bool creates, bool tls)
    {
        var server = await encrypted.StartedAsync();
        var store = $"silent_open_{creates}_{tls}".ToLowerInvariant();
        if (!creates)
        {
            await FillAsync(server, store);
        }

        for (var part = 1; ; part++)
        {
            var name = creates ? $"{store}_{part}" : store;
            await using var proxy = new NetworkProxy(server.ConnectionString);
            var clock = new ControlledTime();
            var master = Create(EncryptedServer.ConnectionString(proxy, tls), name, clock);
            await using var end = new ClosedAtTheEnd(proxy, master);
            proxy.SilenceAtReply(part);
            var failure = await FailureAsync(proxy, clock, OwnThread.Run(() => master.OpenAsync()), $"the open that lost part {part} of what the server sent");
            if (failure is null)
            {
                // The connection, the lock, the store and its journal each take an answer.
                Assert.InRange(part, 6, int.MaxValue);
                return;
            }

            await ExpectNextLeadsAsync(proxy, server, name, failure, creates ? [] : [1L, 2L]);
        }
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_ends_at_its_deadline_wherever_its_path_goes_silent_and_the_next_master_leads(bool tls)
    {
        var server = await encrypted.StartedAsync();
        var store = $"silent_close_{tls}".ToLowerInvariant();
        await FillAsync(server, store);
        for (var part = 1; ; part++)
        {
            await using var proxy = new NetworkProxy(server.ConnectionString);
            var clock = new ControlledTime();
            var master = Create(EncryptedServer.ConnectionString(proxy, tls), store, clock);
            await using var end = new ClosedAtTheEnd(proxy, master);
            await master.OpenAsync(TestContext.Current.CancellationToken);
            proxy.SilenceAtReply(part);
            var failure = await FailureAsync(proxy, clock, OwnThread.Run(() => master.CloseAsync()), $"the close that lost part {part} of what the server sent");
            if (failure is null)
            {
                Assert.InRange(part, 2, int.MaxValue);
                return;
            }

            await ExpectNextLeadsAsync(proxy, server, store, failure, [1L, 2L]);
        }
    }

    // How the call ended: by its deadline once the path is silent, and null when it ended well, with all its answers.
    private static async Task<Exception?> FailureAsync(NetworkProxy proxy, ControlledTime clock, Task call, string name)
    {
        await Eventually.HoldsAsync(() => call.IsCompleted || proxy.IsSilent, $"The path did not go silent, and did not end: {name}.");
        if (proxy.IsSilent)
        {
            // On a thread of its own, which the driver may hold.
            _ = OwnThread.Run(() =>
            {
                clock.Advance(OpenTimeout);
                clock.DeliverDueTimers();
            });
        }

        return await Eventually.EndsAsync(call, name);
    }

    private static async Task ExpectNextLeadsAsync(NetworkProxy proxy, PostgreSqlContainer server, string store, Exception failure, long[] stored)
    {
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(failure).Error);
        proxy.CutSilent();
        proxy.Restore();
        await Eventually.HoldsAsync(async _ => !await server.AskAsync<bool>(PostgreSqlDatabase.StoreLockHeldOf(store)),
            "The server did not let go of the store after the path had come back.");
        await using var next = await LatticeDatabase.OpenAsync(Blobs.Options(new LatticePostgreSqlProvider(server.ConnectionString, store)));
        Assert.Equal(stored, next.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")).Order());
    }

    // One piece in the base, and one in the journal behind it.
    private static async Task FillAsync(PostgreSqlContainer server, string store)
    {
        await using var master = Create(server.ConnectionString, store, new ControlledTime());
        await master.OpenAsync(TestContext.Current.CancellationToken);
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blobs.Blob(blobs, 1, Piece));
        await master.CheckpointAsync(TestContext.Current.CancellationToken);
        await blobs.InsertAsync(Blobs.Blob(blobs, 2, Piece));
    }

    // Without checkpoints of its own, so that the journal stays.
    private static EngineDatabase Create(string connectionString, string store, ControlledTime clock) => EngineDatabase.Create(
        Blobs.Options(new LatticePostgreSqlProvider(connectionString, store)),
        new EngineTestInputs { DeliveryTime = clock, DisableBackgroundMaintenance = true });
}
