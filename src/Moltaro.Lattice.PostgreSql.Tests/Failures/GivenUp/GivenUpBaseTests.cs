using System.Buffers;
using System.Text;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A save or a move of the base, or a read of the journal for it, whose token has fired while the driver does not return. The
// session goes on with the base over another connection, makes the next partition of the journal, learns nothing from the late
// return, and closes beside it (ILatticePersistenceSession.SaveBaseAsync).
[Collection<EncryptedServerCollection>]
public sealed class GivenUpBaseTests(EncryptedServer encrypted)
{
    // A save of so many values is one statement, or a large one with error barriers (StoreChange).
    private const int Small = 1;
    private const int Large = 4;

    // The sequences of one partition of the journal. The commit that reaches the half of the last one has the next created.
    private const ulong Span = 1UL << 18;

    // In the second row of a read. The proxy holds the whole part of the answer with the text, 64 KiB at most, so so much comes
    // between the first row and it.
    private const string Mark = "the answer is held from here on ";
    private const int Part = 64 * 1024;
    private static readonly byte[] _marked = [.. new byte[Part], .. Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(Mark, Part / Mark.Length)))];

    // The answer is lost, and the driver waits for that to its cancel request, which the proxy holds.
    [PostgreSqlTheory]
    [InlineData("save", Small, false)]
    [InlineData("save", Small, true)]
    [InlineData("save", Large, false)]
    [InlineData("save", Large, true)]
    [InlineData("move", Small, false)]
    [InlineData("move", Small, true)]
    public async Task A_save_or_a_move_that_arrived_although_it_was_given_up_leaves_the_base_to_the_next_calls_and_its_late_return_changes_nothing(
        string change, int values, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"base_{change}_{values}_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(Provider(proxy, tls, store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", Small, token);
            await using var given = await GiveUpArrivedAsync(server, proxy, store, session, change, values, token);

            await BesideAsync(() => StoreChange.SendAsync(session, "save", Small, token));
            await BesideAsync(() => StoreChange.SendAsync(session, "move", Small, token));
            await SessionUse.ConfirmBesideAsync(session, "The session took the store that holds its own call for the base for one it has lost.", token);

            await given.ReturnAsync();
            Assert.True(await session.ConfirmLeadershipAsync(token), "The late return of the call made the session take its store for one it has lost.");
            await StoreChange.SendAsync(session, "save", Small, token);
            await StoreChange.SendAsync(session, "move", Small, token);
        }, create: true);
    }

    // The store confirms the call, and its answer comes once the next connection of the base has counted itself. One more on the
    // count for it, and the store would hold less than the session believes to have seen confirmed: the next check of the
    // leadership would end a healthy master. Two looks at the token keep the answer from being counted, in
    // StoreConnection.EndAsync and in PostgreSqlSession.Counted, and this fails only without both: no test can have the token
    // fire between them.
    [PostgreSqlTheory]
    [InlineData("save", Small, false)]
    [InlineData("save", Small, true)]
    [InlineData("save", Large, false)]
    [InlineData("save", Large, true)]
    [InlineData("move", Small, false)]
    [InlineData("move", Small, true)]
    public async Task The_late_success_of_a_save_or_a_move_that_was_given_up_does_not_raise_the_count_that_the_session_has_seen_confirmed(
        string change, int values, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"base_late_{change}_{values}_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(Provider(proxy, tls, store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", Small, token);
            await using var given = await GiveUpArrivedAsync(server, proxy, store, session, change, values, token, answered: true);
            await BesideAsync(() => StoreChange.SendAsync(session, "save", Small, token));
            var process = await BaseProcessAsync(server, store);

            await given.ReturnAsync();
            Assert.True(await session.ConfirmLeadershipAsync(token),
                $"The late success of the {change} raised the count of the base that the session has seen confirmed above the one the store holds: a healthy master would be Faulted at its next check.");

            // The connection that the next calls share is theirs, and stays.
            await StoreChange.SendAsync(session, "save", Small, token);
            Assert.Equal(process, await BaseProcessAsync(server, store));
        }, create: true);
    }

    // The path of the connection goes silent in the middle of the save. The server notices that its client is gone.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_given_up_while_it_was_still_being_sent_is_made_again_beside_its_call(bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"base_cut_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(Provider(proxy, tls, store), async (session, token) =>
        {
            await using var given = await GiveUpSilentAsync(proxy, session, token);
            Assert.True(await EndBaseProcessAsync(server, store), "The server has no process for the connection of the base.");

            await BesideAsync(() => StoreChange.SendAsync(session, "save", Large, token));
            await given.ReturnAsync();
            Assert.True(await session.ConfirmLeadershipAsync(token), "The late return of the save made the session take its store for one it has lost.");
            await StoreChange.SendAsync(session, "save", Large, token);
        }, create: true);
        Assert.Equal(Large, await server.AskAsync<long>($"SELECT count(*) FROM {store}.base"));
    }

    // The driver waits for the first entry as it starts the command, and for a later one in a step of its own (StoreRows).
    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_read_of_the_journal_returns_at_its_token_whichever_entry_the_driver_waits_for_and_the_base_goes_on_beside_it(int entry)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await ProviderWrites.InSessionAsync(Provider(proxy, tls: false, $"base_read_{entry}"), async (session, token) =>
        {
            await CommitMarkedAsync(session, token);
            proxy.HoldRepliesFrom(entry == 1 ? ProviderWrites.Admission(1).OperationId.ToString() : Mark);
            using var attempt = new CancellationTokenSource();
            var entries = session.ReadJournalAsync(0, 2, attempt.Token).GetAsyncEnumerator(CancellationToken.None);
            if (entry == 2)
            {
                Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(token));
            }

            var step = entries.MoveNextAsync().AsTask();
            await Eventually.HoldsAsync(() => step.IsCompleted || proxy.HeldReplies == 1, "The entry did not come.");
            proxy.HoldNext();
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");

            // Well before the minute after which the server ends the held cancel request (authentication_timeout): the driver may
            // let go of the read then.
            await Task.WhenAny(step, Task.Delay(TestWait.Bound / 2, token));
            Assert.True(step.IsCompleted, "The read did not return at its token.");
            SessionUse.ExpectCut("read of the journal", await Eventually.EndsAsync(step));
            await BesideAsync(() => StoreChange.SendAsync(session, "save", Small, token));
            await BesideAsync(() => StoreChange.SendAsync(session, "move", Small, token));

            proxy.ReleaseReplies();
            await proxy.ReleaseNextAsync();
            await firing;
            await StoreChange.SendAsync(session, "save", Small, token);
        }, create: true);
    }

    // The driver registers on its token when a step or the end of the read begins, on the thread of the caller: one that has
    // fired by then has it send its cancel request there, and hold the caller until that is answered.
    [PostgreSqlTheory]
    [InlineData("journal")]
    [InlineData("base")]
    public async Task A_read_whose_token_fires_between_two_rows_returns_from_the_next_step_while_the_store_is_silent(string rows)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await ProviderWrites.InSessionAsync(Provider(proxy, tls: false, $"base_between_{rows}"), async (session, token) =>
        {
            await CommitMarkedAsync(session, token);
            var roots = new[] { new byte[] { 1 }, _marked }
                .Select((image, index) => new LatticeSavedRoot(1, new[] { (byte)index }, index + 1, new ReadOnlySequence<byte>(image)));
            await session.SaveBaseAsync(default, roots.ToArray(), ProgressReports.Ignored, token);

            proxy.HoldRepliesFrom(Mark);
            using var attempt = new CancellationTokenSource();
            await (rows == "base"
                ? CutBetweenRowsAsync(session.ReadBaseAsync(attempt.Token), token)
                : CutBetweenRowsAsync(session.ReadJournalAsync(0, 2, attempt.Token), token));

            async Task CutBetweenRowsAsync<T>(IAsyncEnumerable<T> read, CancellationToken token)
            {
                var steps = read.GetAsyncEnumerator(CancellationToken.None);
                Assert.True(await steps.MoveNextAsync().AsTask().WaitAsync(token));
                await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The second row did not come.");
                proxy.HoldNext();
                await attempt.CancelAsync();
                var step = OwnThread.Run(() => steps.MoveNextAsync());

                // Well before the server ends the held cancel request (authentication_timeout).
                await Task.WhenAny(step, Task.Delay(TestWait.Bound / 2, token));
                Assert.True(step.IsCompleted, $"The read of the {rows} did not return from the step after its token.");
                SessionUse.ExpectCut($"read of the {rows}", await Eventually.EndsAsync(step));
                await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
                proxy.ReleaseReplies();
                await proxy.ReleaseNextAsync();
            }
        }, create: true);
    }

    // The first row is there before the driver waits for it, and the token has fired meanwhile: the read ends between two steps
    // of the driver, with the rest of the answer unread. The close waits for the connection of the read.
    [PostgreSqlFact]
    public async Task The_connection_of_a_read_whose_first_row_came_as_its_token_fired_ends_while_the_store_is_silent()
    {
        const string Store = "base_first_row";
        var token = TestContext.Current.CancellationToken;
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var session = await Provider(proxy, tls: false, Store).OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);
        await CommitMarkedAsync(session, token);

        // The first save opens the connection of the base.
        await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
        proxy.HoldRepliesFrom(Mark);
        proxy.HoldNext();
        using var attempt = new CancellationTokenSource();

        // What the proxy holds begins behind the first row.
        var came = false;
        using var firing = new TokenAfterSend($"Application Name={Store}", 1, attempt,
            () => came = SpinWait.SpinUntil(() => proxy.HeldReplies == 1, TestWait.Bound));
        var read = OwnThread.Run(() => session.ReadJournalAsync(0, 2, attempt.Token).GetAsyncEnumerator(CancellationToken.None).MoveNextAsync());
        await Eventually.HoldsAsync(() => attempt.IsCancellationRequested,
            "The token did not fire: the driver did not send the read on the thread of its caller.");
        Assert.True(came, "The first row had not come when the token fired.");
        SessionUse.ExpectCut("read of the journal", await Eventually.EndsAsync(read));
        await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
        await proxy.ReleaseNextAsync();

        var closing = OwnThread.Run(() => session.CloseAsync(token));
        Assert.Null(await Eventually.EndsAsync(closing));
    }

    // The save returns only with the driver, but it gives its task back: the driver sends its cancel request on another thread,
    // also when the token has fired before the driver registers on it.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_whose_token_fires_when_the_driver_has_sent_it_does_not_hold_the_thread_of_its_caller(bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"base_sent_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(Provider(proxy, tls, store), async (session, token) =>
        {
            // The first save opens the connection of the base.
            await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
            proxy.HoldReplies();
            proxy.HoldNext();
            using var attempt = new CancellationTokenSource();
            using var firing = new TokenAfterSend($"Application Name={store}", 1, attempt);
            var begun = OwnThread.Run<Task>(() => StoreChange.SendAsync(session, "save", Small, attempt.Token));

            // Well before the server ends the held cancel request (authentication_timeout).
            await Task.WhenAny(begun, Task.Delay(TestWait.Bound / 2, token));
            Assert.True(begun.IsCompleted, "The driver held the thread on which the save was called.");
            Assert.True(attempt.IsCancellationRequested, "The token did not fire: the driver did not send the save on the thread of its caller.");
            var save = await begun;
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            Assert.False(save.IsCompleted, "The save returned while the driver still had what was lent for it.");

            proxy.ReleaseReplies();
            await proxy.ReleaseNextAsync();
            Assert.NotNull(await Eventually.EndsAsync(save));
            await StoreChange.SendAsync(session, "save", Small, token);
        }, create: true);
    }

    // No commit waits for the partition, but one that reaches it finds it only once it is made.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_next_partition_of_the_journal_is_made_beside_a_save_that_was_given_up_and_a_commit_reaches_it(bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"base_partition_{tls}".ToLowerInvariant();
        var provider = Provider(proxy, tls, store);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        await MoveSequenceAsync((Span / 2) - 1);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await using var given = await GiveUpArrivedAsync(server, proxy, store, session, "save", Small, token);
            await CommitAsync(session, Span / 2, 1, token);
            await Eventually.HoldsAsync(async _ => await server.AskAsync<long>($"SELECT count(*) FROM pg_inherits WHERE inhparent = '{store}.journal'::regclass") == 2,
                "The next partition was not made beside a save that was given up.");

            await MoveSequenceAsync(Span - 1);
            await CommitAsync(session, Span, 2, token);
            await given.ReturnAsync();
        });

        Task MoveSequenceAsync(ulong sequence) => server.ExecuteAsync($"UPDATE {store}.control SET sequence = {sequence}");
    }

    // The close has a short time of its own. What the driver still holds goes with the call.
    [PostgreSqlTheory]
    [InlineData("save", false)]
    [InlineData("save", true)]
    [InlineData("move", false)]
    [InlineData("move", true)]
    public async Task A_session_closes_and_lets_its_store_go_beside_a_save_or_a_move_that_the_driver_does_not_end(string change, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"base_close_{change}_{tls}".ToLowerInvariant();
        using var bound = new CancellationTokenSource(TestWait.Bound);
        var session = await Provider(proxy, tls, store).OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, bound.Token);
        await StoreChange.SendAsync(session, "commit", Small, bound.Token);
        await using var given = change == "save"
            ? await GiveUpSilentAsync(proxy, session, bound.Token)
            : await GiveUpArrivedAsync(server, proxy, store, session, change, Small, bound.Token);

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closing = OwnThread.Run(() => session.CloseAsync(limit.Token));
        await Eventually.EndsAsync(closing);
        await Eventually.HoldsAsync(async _ => !await server.AskAsync<bool>(PostgreSqlDatabase.StoreLockHeldOf(store)),
            "The session still held its store after the close.");
        await given.ReturnAsync();
    }

    // The server knows the processes of the session by the name of its store.
    private static LatticePostgreSqlProvider Provider(NetworkProxy proxy, bool tls, string store) =>
        new(new NpgsqlConnectionStringBuilder(EncryptedServer.ConnectionString(proxy, tls)) { ApplicationName = store }.ConnectionString, store);

    // The call stands in the store, its token has fired, and the driver waits for the answer to its cancel request. The answer to
    // the call itself is lost or, with answered, comes once the driver is let go on.
    private static async Task<GivenUpCall> GiveUpArrivedAsync(PostgreSqlContainer server, NetworkProxy proxy, string store,
        ILatticePersistenceSession session, string change, int values, CancellationToken token, bool answered = false)
    {
        // The first save opens the connection of the base, which is the last one of the proxy then.
        await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
        var before = await CountAsync();
        if (answered)
        {
            proxy.HoldReplies();
        }
        else
        {
            proxy.DropRepliesOfLast();
        }

        var attempt = new CancellationTokenSource();
        var call = Task.Run(() => StoreChange.SendAsync(session, change, values, attempt.Token), token);
        await Eventually.HoldsAsync(async _ => call.IsCompleted || await CountAsync() > before, $"The {change} did not arrive.");
        proxy.HoldNext();
        var firing = OwnThread.Run(attempt.Cancel);
        await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
        return new GivenUpCall(call, firing, attempt, () =>
        {
            proxy.ReleaseReplies();
            return proxy.ReleaseNextAsync();
        });

        Task<long> CountAsync() => server.AskAsync<long>($"SELECT generation FROM {store}.base_position");
    }

    // A large save whose connection went silent in its middle, and whose token has fired.
    private static async Task<GivenUpCall> GiveUpSilentAsync(NetworkProxy proxy, ILatticePersistenceSession session, CancellationToken token)
    {
        await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AtByte(Large * Transfer.LargeGroupBytes / 4, () =>
        {
            proxy.SilenceLast();
            silent.SetResult();
        });
        var attempt = new CancellationTokenSource();
        var call = Task.Run(() => StoreChange.SendAsync(session, "save", Large, attempt.Token), token);
        await silent.Task.WaitAsync(token);
        var firing = OwnThread.Run(attempt.Cancel);
        await Eventually.HoldsAsync(() => attempt.IsCancellationRequested, "The token did not fire.");
        return new GivenUpCall(call, firing, attempt, () =>
        {
            proxy.CutSilent();
            return Task.CompletedTask;
        });
    }

    // On a thread of its own: a session that waits for the driver of the other call would hold the test without an end.
    private static async Task BesideAsync(Func<Task> call)
    {
        var beside = OwnThread.Run(call);
        Assert.Null(await Eventually.EndsAsync(beside));
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, ulong sequence, byte write, CancellationToken token) =>
        Assert.Equal(sequence, await session.CommitAsync(sequence - 1, 1, new byte[] { 2 },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    // A small entry of the journal, and one that holds the text.
    private static async Task CommitMarkedAsync(ILatticePersistenceSession session, CancellationToken token)
    {
        await CommitAsync(session, 1, 1, token);
        var second = new LatticePersistenceDecision(ProviderWrites.Admission(2), new byte[] { 1 }, new ReadOnlySequence<byte>(_marked));
        Assert.Equal(2UL, await session.CommitAsync(1, 1, new byte[] { 2 }, new[] { second }, ProgressReports.Ignored, token));
    }

    // The process of the server for the connection of the base that was opened last.
    private static async Task<int> BaseProcessAsync(PostgreSqlContainer server, string store) => await server.AskAsync<int>($"""
        SELECT pid FROM pg_stat_activity WHERE application_name = '{store}' AND pid <> {await SessionUse.LeaderAsync(server, store)}
        ORDER BY backend_start DESC LIMIT 1
        """);

    // Ends the process of the server for the connection of the base, as its keepalives do once the client is gone. True when
    // there was one.
    private static async Task<bool> EndBaseProcessAsync(PostgreSqlContainer server, string store) => await server.AskAsync<bool>($"""
        SELECT coalesce(bool_and(pg_terminate_backend(pid, 10000)), false) FROM pg_stat_activity
        WHERE application_name = '{store}' AND pid <> {await SessionUse.LeaderAsync(server, store)}
        """);

    // A call that its token did not end, until the driver is let go on. A test that fails lets it go before its session closes.
    private sealed class GivenUpCall(Task call, Task firing, CancellationTokenSource attempt, Func<Task> letDriverGoOnAsync) : IAsyncDisposable
    {
        private bool _returned;

        public async Task ReturnAsync()
        {
            _returned = true;
            await letDriverGoOnAsync();
            Assert.NotNull(await Eventually.EndsAsync(call));
            await firing;
            attempt.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (!_returned)
            {
                await letDriverGoOnAsync();
            }
        }
    }
}
