using Moltaro.Lattice.Engine;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The close of a master whose whole path to its real store went silent in the middle of a save of the base. The driver has ten
// minutes for its cancel request, so a close that waits for it does not end within the bound of the test.
[Collection<EncryptedServerCollection>]
public sealed class SilentSaveTests(EncryptedServer encrypted)
{
    private const int Piece = 1024 * 1024;
    private const int Pieces = 4;

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_Ready_and_a_Faulted_master_close_beside_a_save_of_the_base_that_the_driver_does_not_end_and_lose_nothing(bool faulted, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"silent_save_{faulted}_{tls}".ToLowerInvariant();
        var provider = new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store);
        var master = EngineDatabase.Create(Blobs.Options(provider, Attempt, open: 5 * Attempt, recovery: Attempt), new EngineTestInputs());
        await using var end = new ClosedAtTheEnd(proxy, master);
        await master.OpenAsync(TestContext.Current.CancellationToken);
        var blobs = master.Set("Blob");
        for (var piece = 1; piece <= Pieces; piece++)
        {
            await blobs.InsertAsync(Blobs.Blob(blobs, piece, Piece));
        }

        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AtByte(Pieces * Piece / 4, () =>
        {
            proxy.StopReceiving();
            proxy.SilenceOpen();
            silent.SetResult();
        });
        var checkpoint = master.CheckpointAsync(TestContext.Current.CancellationToken);
        await silent.Task.WaitAsync(TestWait.Bound);
        if (faulted)
        {
            var fifth = blobs.InsertAsync(Blobs.Blob(blobs, Pieces + 1, 1)).AsTask();
            ExpectError(LatticeErrorEnum.IndeterminateOutcome, await Eventually.EndsAsync(fifth));
            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, () => $"The master is {master.State}.");
        }

        var closing = await Eventually.EndsAsync(OwnThread.Run(() => master.CloseAsync()));
        var disposing = await Eventually.EndsAsync(OwnThread.Run(() => master.DisposeAsync()));
        if (!faulted)
        {
            // It still leads, and no answer confirms that it let its store go (ILatticeDatabase.CloseAsync).
            ExpectError(LatticeErrorEnum.Unavailable, closing);
            ExpectError(LatticeErrorEnum.Unavailable, disposing);
        }

        Assert.NotNull(await Eventually.EndsAsync(checkpoint));
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);

        proxy.CutSilent();
        proxy.Restore();
        await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, store);
        await using var next = await LatticeDatabase.OpenAsync(Blobs.Options(new LatticePostgreSqlProvider(server.ConnectionString, store)));
        long[] stored = [.. next.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")).Order()];

        // The fifth write may be there: the proxy was already reading from that idle connection when the path went silent, and
        // passes on what it reads first.
        Assert.Equal(faulted && stored.Contains(5L) ? [1L, 2L, 3L, 4L, 5L] : [1L, 2L, 3L, 4L], stored);
    }

    private static void ExpectError(LatticeErrorEnum error, Exception? told) =>
        Assert.Equal(error, Assert.IsType<LatticeException>(told).Error);

    // The path first: a master that still waits for the save would not end. The test has asked how the close ended, unless it
    // failed before, and that failure is the one to show.
    private sealed class ClosedAtTheEnd(NetworkProxy proxy, EngineDatabase master) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            proxy.CutSilent();
            proxy.Restore();
            await master.CloseAsync().AsTask().WaitAsync(TestWait.Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
