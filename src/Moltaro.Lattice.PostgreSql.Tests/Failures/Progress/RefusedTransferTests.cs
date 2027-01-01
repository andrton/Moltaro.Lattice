using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.Progress.Blobs;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A large call that the store refuses while the rest of it is still on its way. The refusal is the store's word that
// nothing of the call took effect, whatever becomes of the connection after it; without that word a call that its token
// ended has an unknown outcome (ILatticePersistenceSession, the kinds of failure). And the call ends when the store makes
// no more progress with it, as any other does.
public sealed class RefusedTransferTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The connect timeout of the provider's connection, twice of which the driver may take to end a call on a silent
    // network, and what the end may lag behind that (ProgressingTransferTests). Below the 15 seconds of Npgsql, so that the longest
    // call allowed here ends 10 seconds before the recovery wait does, inside which the refusal of a commit given up counts.
    private const int ConnectSeconds = 5;
    private static readonly TimeSpan EndOfCall = DefaultAttempt + (2 * TimeSpan.FromSeconds(ConnectSeconds)) + TimeSpan.FromSeconds(10);

    // The values a call carries, each half of a statement: the first statement of a save arrives whole before the store
    // refuses it, and three more follow.
    private const int Values = 8;
    private const int ValueBytes = Transfer.LargeGroupBytes / 2;

    // A second for each statement, so that most of a call is still on its way when the refusal of its first is read.
    private const int BytesPerSecond = Transfer.LargeGroupBytes;

    [PostgreSqlFact]
    public async Task A_large_write_batch_the_store_refused_before_the_network_went_silent_ends_with_Unavailable_and_is_not_sent_again()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var watched = Watched(proxy, "silent_commit");
        await using var master = await LatticeDatabase.OpenAsync(Options(watched, DefaultAttempt));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Values; id++)
        {
            batch.Insert(Blob(blobs, id, ValueBytes));
        }

        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "silent_commit", "commit");
        proxy.BytesPerSecond = BytesPerSecond;
        var told = await EndedInSilenceAsync(proxy, refusal, watched, () => batch.CommitAsync().AsTask());

        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(told).Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        Assert.Equal(1, watched.Calls);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [PostgreSqlFact]
    public async Task A_large_save_of_the_base_the_store_refused_before_the_network_went_silent_ends_and_the_next_write_and_save_succeed()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var watched = Watched(proxy, "silent_save");
        await using var master = EngineDatabase.Create(Options(watched, DefaultAttempt), new EngineTestInputs { DisableBackgroundMaintenance = true });
        await master.OpenAsync().AsTask().WaitAsync(TestWait.Bound);
        var blobs = master.Set("Blob");
        for (var id = 1L; id <= Values; id++)
        {
            await blobs.InsertAsync(Blob(blobs, id, ValueBytes));
        }

        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "silent_save", "save");
        proxy.BytesPerSecond = BytesPerSecond;
        var told = await EndedInSilenceAsync(proxy, refusal, watched, () => master.CheckpointAsync(TestContext.Current.CancellationToken));

        // Unlike the commit: a late refusal decides the outcome of a write, and nobody waits for the outcome of a save.
        Assert.Equal("The store did not answer within the attempt.", Assert.IsType<OperationCanceledException>(told).Message);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, Values + 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        await master.CheckpointAsync(TestContext.Current.CancellationToken).WaitAsync(TestWait.Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The token fires at the moment the driver has read the refusal, while it still has the rest to read.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    public async Task A_large_call_whose_token_fires_just_after_its_refusal_is_read_reports_Unavailable(string call)
    {
        var store = $"refused_first_{call}";
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, call);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var refused = await ErrorOfAsync(refusal.WhenReadAsync(attempt.Cancel, () => StoreChange.SendAsync(session, call, Values, attempt.Token)));

            Assert.Equal(LatticeErrorEnum.Unavailable, refused);

            await refusal.LiftAsync();
            await SucceedsOnceLeadingAsync(session, call, token);
        }, create: true);
    }

    // The network holds the refusal until the token has ended the call: the session never hears it.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    public async Task A_large_call_whose_token_fires_before_its_refusal_arrives_reports_IndeterminateOutcome(string call)
    {
        var store = $"refused_late_{call}";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, call);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            proxy.HoldRepliesFrom(refusal.Message);
            var sent = StoreChange.SendAsync(session, call, Values, attempt.Token);
            await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The proxy held no refusal.");
            await attempt.CancelAsync();
            var error = await ErrorOfAsync(sent);
            proxy.ReleaseReplies();

            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error);
            await refusal.LiftAsync();
            await SucceedsOnceLeadingAsync(session, call, token);
        }, create: true);
    }

    // The network goes silent at the moment the driver has read the refusal of the call, and is back once the call of the provider
    // has ended: the engine may have given it up before, and then needs its store for the outcome. Returns how the run ended.
    private static async Task<Exception?> EndedInSilenceAsync(NetworkProxy proxy, StoreRefusal refusal, WatchedProvider watched, Func<Task> run)
    {
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = refusal.WhenReadAsync(() =>
        {
            proxy.StopReceiving();
            silent.SetResult();
        }, run);
        WatchedCall call;
        Exception? ended;
        try
        {
            call = await watched.First.WaitAsync(TestWait.Bound);
            await silent.Task.WaitAsync(TestWait.Bound);
            await Task.WhenAny(call.Ended, Task.Delay(EndOfCall, TestContext.Current.CancellationToken));
            Assert.True(call.Ended.IsCompleted, $"The call had not ended {EndOfCall.TotalSeconds} s after the network went silent.");
        }
        finally
        {
            proxy.BytesPerSecond = null;
            proxy.Restore();
            ended = await Record.ExceptionAsync(() => running.WaitAsync(TestWait.Bound));
        }

        var sinceProgress = Stopwatch.GetElapsedTime(call.LastProgress, call.EndedAt);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"The provider returned {(sinceProgress - DefaultAttempt).TotalSeconds:F1} s after the token fired, which is {DefaultAttempt.TotalSeconds} s after the last progress.");
        Assert.True(sinceProgress <= EndOfCall, $"The call ended {sinceProgress.TotalSeconds:F1} s after its last progress.");
        return ended;
    }

    private static WatchedProvider Watched(NetworkProxy proxy, string store)
    {
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
        return new WatchedProvider(new LatticePostgreSqlProvider(connection, store), Transfer.LargeGroupBytes);
    }

    // The same call again. A commit gives the counters and the operations of the first one, so it would fail had that one
    // taken effect.
    private static async Task SucceedsOnceLeadingAsync(ILatticePersistenceSession session, string call, CancellationToken token)
    {
        Assert.True(await ProviderFailures.ConfirmAsync(session, token));
        await StoreChange.SendAsync(session, call, Values, token);
    }

    private static async Task<LatticeErrorEnum> ErrorOfAsync(Task call) =>
        (await Assert.ThrowsAsync<LatticeException>(() => call.WaitAsync(TestWait.Bound))).Error;
}
