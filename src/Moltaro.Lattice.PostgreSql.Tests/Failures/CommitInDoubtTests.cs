using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A session gave up on a commit and does not know its outcome. The server process it sent the commit to holds the store and does
// not learn that its client is gone: the proxy keeps the server's side of the connection open. That process is left alone while
// the commit can still arrive there, and is ended once nothing of it is on its way
// (docs/design/milestone-1-engine-contract.md, "How the provider takes the leadership back").
public sealed class CommitInDoubtTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Just below the size of a large write: it goes out as one statement, without progress before its end.
    private const int Bytes = Transfer.LargeGroupBytes - Transfer.Margin;

    // What the first statement behind each error barrier of a large commit begins with.
    private const string Guard = "LOCK";

    // The rest of the commit is on its way behind the point where the proxy holds it: the middle of a statement, or an error
    // barrier of a large commit, where the server waits for the next statement.
    [PostgreSqlTheory]
    [InlineData("inside_statement", 1)]
    [InlineData("behind_barrier", 4)]
    public async Task A_session_whose_commit_is_still_arriving_leaves_the_process_that_receives_it_alone_and_finds_the_commit_later(string store, int values)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            var process = await database.LeadershipBackendAsync(store);
            if (store == "behind_barrier")
            {
                proxy.HoldBehind(Guard);
            }
            else
            {
                proxy.AtByte(Transfer.LargeGroupBytes / 4, proxy.StallLast);
            }

            await GiveUpAsync(session, values, _ => Task.FromResult(proxy.HoldsCommit), token);
            proxy.Restore();

            for (var question = 0; question < 3; question++)
            {
                var told = await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(token).AsTask());
                Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable },
                    $"While its commit was still arriving, the session was told {told?.ToString() ?? "that it leads"}.");
                Assert.Equal(process, await database.LeadershipBackendAsync(store));

                // Nobody is told that the store lacks what may still commit there.
                var lookup = await Assert.ThrowsAsync<LatticeException>(() => FindAsync(session, token));
                Assert.Equal(LatticeErrorEnum.LeadershipLost, lookup.Error);
            }

            await proxy.ReleaseAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await FindAsync(session, token));
        }, create: true);
    }

    // The path drops with a small commit on it, and new connections pass. Either nothing of the commit arrived, or it is done and
    // its answer is lost. The server would notice the dropped path itself some ten seconds later, and here never.
    [PostgreSqlTheory]
    [InlineData("nothing_arrived")]
    [InlineData("answer_lost")]
    public async Task A_session_whose_commit_is_not_arriving_any_more_does_not_wait_until_the_server_notices_the_dropped_path(string store)
    {
        var committed = store == "answer_lost";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            if (committed)
            {
                proxy.DropRepliesOfLast();
                await GiveUpAsync(session, 1, async _ =>
                    await database.AskAsync<long>($"SELECT count(*) FROM {store}.receipts") == 1, token, proxy.StallLast);
            }
            else
            {
                proxy.StallLast();
                await GiveUpAsync(session, 1, _ => Task.FromResult(proxy.HoldsCommit), token);
            }

            proxy.Restore();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.Equal(committed, await FindAsync(session, token) is not null);
        }, create: true);
    }

    // PostgreSQL said that it rolled the commit back, so nothing is in doubt.
    [PostgreSqlFact]
    public async Task A_session_whose_large_commit_was_refused_commits_again_without_waiting_for_what_is_still_arriving_of_it()
    {
        const string Store = "refused_arriving";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, Store, "commit");
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            proxy.AtByte(Transfer.LargeGroupBytes, proxy.StallLast);
            var refused = refusal.WhenReadAsync(read.SetResult, () => StoreChange.SendAsync(session, "commit", 4, attempt.Token));
            await read.Task.WaitAsync(token);
            await Eventually.HoldsAsync(() => refused.IsCompleted || proxy.HeldBytes > 0, "Nothing of the commit was left to arrive.");
            await attempt.CancelAsync();
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => refused)).Error);
            Assert.True(proxy.HeldBytes > 0, "The whole commit had arrived.");
            proxy.Restore();
            await refusal.LiftAsync();

            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await StoreChange.SendAsync(session, "commit", 1, token);
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData("late_bytes", false)]
    [InlineData("late_statements", true)]
    public async Task A_write_whose_last_bytes_arrive_after_its_attempt_ended_succeeds_and_is_sent_once(string store, bool large)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, store));
        await using (var master = await LatticeDatabase.OpenAsync(Blobs.Options(attempts, TestWait.Bound)))
        {
            var write = await HeldWriteAsync(master, proxy, attempts, large);
            await UntilAskedAsync(write, attempts);

            await proxy.ReleaseAsync();
            Assert.True((await write.WaitAsync(TestWait.Bound)).Changed);
            Assert.Equal(1, attempts.Commits);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }

        Assert.Equal(1L, await database.AskAsync<long>($"SELECT count(*) FROM {store}.receipts"));
    }

    // The driver was still sending, so the end of the write never arrives. The process receives what the system had taken, meets
    // the end of the connection behind it and rolls back.
    [PostgreSqlFact]
    public async Task A_write_whose_attempt_ended_while_it_was_still_being_sent_is_sent_a_second_time_and_stored_once()
    {
        const string Store = "cut_short";
        await using var proxy = new NetworkProxy(database.ConnectionString, buffer: 64 * 1024);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, Store));
        await using (var master = await LatticeDatabase.OpenAsync(Blobs.Options(attempts, TestWait.Bound)))
        {
            var blobs = master.Set("Blob");
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.AtByte(Bytes / 2, () =>
            {
                proxy.Refuse();
                proxy.StopReceiving();
                stopped.SetResult();
            });
            var write = blobs.InsertAsync(Blobs.Blob(blobs, 1, Bytes)).AsTask();
            await stopped.Task.WaitAsync(TestWait.Bound);
            await attempts.EndCommitAsync();

            proxy.StallLast();
            proxy.Restore();
            await Eventually.HoldsAsync(() => proxy.Abandoned == 1, "The proxy did not come to the end of what was sent.");
            Assert.False(proxy.HoldsCommit, "The system had taken the whole write from the driver.");
            await UntilAskedAsync(write, attempts);

            await proxy.ReleaseAsync();
            Assert.True((await write.WaitAsync(TestWait.Bound)).Changed);
            Assert.Equal(2, attempts.Commits);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }

        Assert.Equal(1L, await database.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts"));
    }

    // What the process does is looked at anew with every question: it receives the write at first, and waits for as long as the
    // standby is away once the rest has arrived.
    [PostgreSqlFact]
    public async Task A_write_whose_last_bytes_arrive_while_the_standby_is_away_does_not_keep_the_store_and_is_sent_once()
    {
        const string Store = "late_wait";
        await using var server = await PostgreSqlContainer.StartAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, Store));
        await using var master = await LatticeDatabase.OpenAsync(Blobs.Options(attempts, TestWait.Bound, recovery: 2 * TestWait.Bound));
        await server.RequireStandbyAsync("nobody");
        var process = await server.AskAsync<int>($"SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND classid = {PostgreSqlDatabase.StoreLockKey}");
        var write = await HeldWriteAsync(master, proxy, attempts, large: false);
        await UntilAskedAsync(write, attempts);

        await proxy.ReleaseAsync();
        await Eventually.HoldsAsync(async _ => !await server.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})"),
            "The process that waits for the standby keeps the store.");

        await server.RequireStandbyAsync("");
        Assert.True((await write.WaitAsync(TestWait.Bound)).Changed);
        Assert.Equal(1, attempts.Commits);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // Not the end of a store that answers and does not confirm, after which the master would stay Ready.
    [PostgreSqlFact]
    public async Task A_write_that_is_still_arriving_when_the_recovery_wait_ends_is_uncertain_and_the_master_faults()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, "never_arrives"));
        await using var master = await LatticeDatabase.OpenAsync(Blobs.Options(attempts, TestWait.Bound, recovery: TimeSpan.FromSeconds(3)));
        var write = await HeldWriteAsync(master, proxy, attempts, large: false);

        var ended = await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
        Assert.True(ended is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome } && master.State == LatticeDatabaseStateEnum.Faulted,
            $"The write, sent {attempts.Commits} times, ended with {ended?.ToString() ?? "a success"}, and the master is {master.State}.");
        Assert.Contains("could not be reached", ended!.ToString(), StringComparison.Ordinal);
    }

    // A write whose attempt has ended while the proxy holds the rest of it: the second half of one statement, or of a large
    // write everything behind the first error barrier. New connections pass. The task of the write is wrapped, so that awaiting
    // this does not await it.
    private static async Task<Task<LatticeWriteResult>> HeldWriteAsync(ILatticeDatabase master, NetworkProxy proxy, AttemptProvider attempts, bool large)
    {
        var blobs = master.Set("Blob");
        if (large)
        {
            proxy.HoldBehind(Guard);
        }
        else
        {
            proxy.AtByte(Bytes / 2, proxy.StallLast);
        }

        var write = blobs.InsertAsync(Blobs.Blob(blobs, 1, large ? 2 * Transfer.LargeGroupBytes : Bytes)).AsTask();
        await Eventually.HoldsAsync(() => write.IsCompleted || proxy.HoldsCommit, "The proxy did not hold the rest of the write.");
        await attempts.EndCommitAsync();
        proxy.Restore();
        return write;
    }

    // Until the master was told three times that an earlier connection still holds the store, while the write still arrives there.
    private static async Task UntilAskedAsync(Task write, AttemptProvider attempts)
    {
        await Eventually.HoldsAsync(() => write.IsCompleted || attempts.Commits > 1 || attempts.StillHeld >= 3,
            "The master did not ask for its store three times.");
        Assert.True(attempts.Commits == 1 && !write.IsCompleted, $"The write was sent {attempts.Commits} times before its last bytes arrived.");
    }

    // The session's first commit, on which its token fires once it is held; before runs in between.
    private static async Task GiveUpAsync(ILatticePersistenceSession session, int values, Func<CancellationToken, Task<bool>> held,
        CancellationToken token, Action? before = null)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var commit = StoreChange.SendAsync(session, "commit", values, attempt.Token);
        await Eventually.HoldsAsync(async limit => commit.IsCompleted || await held(limit), "The commit did not come to the point where it is held.");
        before?.Invoke();
        await attempt.CancelAsync();
        var told = await Assert.ThrowsAsync<LatticeException>(() => commit);
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, told.Error);
    }

    private static Task<LatticePersistenceReceipt?> FindAsync(ILatticePersistenceSession session, CancellationToken token) =>
        session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token).AsTask();
}
