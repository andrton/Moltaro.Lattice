using System.Buffers;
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
    // network, and what the end may lag behind that (ProgressingTransferTests).
    private const int ConnectSeconds = 2;
    private static readonly TimeSpan EndOfCall = DefaultAttempt + (2 * TimeSpan.FromSeconds(ConnectSeconds)) + TimeSpan.FromSeconds(10);

    // The values a call carries, each half of a statement: the first statement of a save arrives whole before the store
    // refuses it, and three more follow.
    private const int Values = 8;
    private const int ValueBytes = Transfer.LargeGroupBytes / 2;

    // A second for each statement, so that most of a call is still on its way when the refusal of its first is read.
    private const int BytesPerSecond = Transfer.LargeGroupBytes;

    [PostgreSqlFact(Skip = StoreRefusal.EndNotMended)]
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
        await EndsInSilenceAsync(proxy, refusal, watched, () => batch.CommitAsync().AsTask());

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        Assert.Equal(1, watched.Calls);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [PostgreSqlFact(Skip = StoreRefusal.EndNotMended)]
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
        await EndsInSilenceAsync(proxy, refusal, watched, () => master.CheckpointAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, Values + 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        await master.CheckpointAsync(TestContext.Current.CancellationToken).WaitAsync(TestWait.Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The token fires at the moment the driver has read the refusal, while it still has the rest to read.
    [PostgreSqlTheory]
    [InlineData("commit", Skip = StoreRefusal.EndNotMended)]
    [InlineData("save")]
    public async Task A_large_call_whose_token_fires_just_after_its_refusal_is_read_reports_Unavailable(string call)
    {
        var store = $"refused_first_{call}";
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, call);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            using (refusal.WhenRead(attempt.Cancel))
            {
                Assert.Equal(LatticeErrorEnum.Unavailable, await ErrorOfAsync(SendAsync(session, call, attempt.Token)));
                Assert.True(attempt.IsCancellationRequested, "The driver read no refusal.");
            }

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
            var sent = SendAsync(session, call, attempt.Token);
            await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The proxy held no refusal.");
            await attempt.CancelAsync();
            var error = await ErrorOfAsync(sent);
            proxy.ReleaseReplies();

            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error);
            await refusal.LiftAsync();
            await SucceedsOnceLeadingAsync(session, call, token);
        }, create: true);
    }

    // The network goes silent at the moment the driver has read the refusal of the call, and is back once the call ended.
    private static async Task EndsInSilenceAsync(NetworkProxy proxy, StoreRefusal refusal, WatchedProvider watched, Func<Task> run)
    {
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reading = refusal.WhenRead(() =>
        {
            proxy.StopReceiving();
            silent.SetResult();
        });
        var running = run();
        WatchedCall call;
        try
        {
            call = await watched.First.WaitAsync(TestWait.Bound);
            await silent.Task.WaitAsync(TestWait.Bound);
            await Task.WhenAny(call.Ended, Task.Delay(EndOfCall, TestContext.Current.CancellationToken));
            Assert.True(call.Ended.IsCompleted, $"The call had not ended {EndOfCall.TotalSeconds} s after the network went silent.");
            Assert.Equal(LatticeErrorEnum.Unavailable, await ErrorOfAsync(running));
        }
        finally
        {
            proxy.BytesPerSecond = null;
            proxy.Restore();
            await Record.ExceptionAsync(() => running.WaitAsync(TestWait.Bound));
        }

        var sinceProgress = Stopwatch.GetElapsedTime(call.LastProgress, call.EndedAt);
        Assert.True(sinceProgress <= EndOfCall, $"The call ended {sinceProgress.TotalSeconds:F1} s after its last progress.");
    }

    private static WatchedProvider Watched(NetworkProxy proxy, string store)
    {
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
        return new WatchedProvider(new LatticePostgreSqlProvider(connection, store), Transfer.LargeGroupBytes);
    }

    // The first commit of a store, or a save of its base, of the values.
    private static Task SendAsync(ILatticePersistenceSession session, string call, CancellationToken token)
    {
        var values = Enumerable.Range(1, Values).Select(n => (Id: (byte)n, Bytes: new ReadOnlySequence<byte>(new byte[ValueBytes])));
        return call == "commit"
            ? session.CommitAsync(0, Values, new byte[] { 1 },
                values.Select(value => new LatticePersistenceDecision(ProviderWrites.Admission(value.Id), new[] { value.Id }, value.Bytes)).ToArray(),
                ProgressReports.Ignored, token).AsTask()
            : session.SaveBaseAsync(default, values.Select(value => new LatticeSavedRoot(1, new[] { value.Id }, value.Id, value.Bytes)).ToArray(),
                ProgressReports.Ignored, token).AsTask();
    }

    // The same call again. A commit gives the counters and the operations of the first one, so it would fail had that one
    // taken effect.
    private static async Task SucceedsOnceLeadingAsync(ILatticePersistenceSession session, string call, CancellationToken token)
    {
        Assert.True(await ProviderFailures.ConfirmAsync(session, token));
        await SendAsync(session, call, token);
    }

    private static async Task<LatticeErrorEnum> ErrorOfAsync(Task call) =>
        (await Assert.ThrowsAsync<LatticeException>(() => call.WaitAsync(TestWait.Bound))).Error;
}
