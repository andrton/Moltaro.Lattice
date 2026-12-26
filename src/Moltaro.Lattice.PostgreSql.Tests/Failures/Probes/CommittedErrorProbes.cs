using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Unavailable means that nothing of a commit took effect, by the store's own word (ILatticePersistenceSession). An error
// that PostgreSQL reports for the COMMIT is not always that word. A cancel that arrives while the commit is written to
// the disk stays pending until the transaction has committed, and a server that logs the duration of the COMMIT meets it
// there: it answers "COMMIT" and then the error 57014. The probe widens that moment to 100 ms with commit_delay.
public sealed class CommittedErrorProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The advisory lock that a deferred trigger on the receipts waits for at the COMMIT, held by the probe.
    private const long Gate = 7_301_030;

    // A cancel that comes before that moment or after it proves nothing, so a round is made again on a new store, with the
    // cancel moved towards the moment (CancelAim).
    private const int Rounds = 20;

    [PostgreSqlTheory]
    [InlineData("admin_small", 1, true)]
    [InlineData("admin_large", 5, true)]
    [InlineData("token_small", 1, false)]
    [InlineData("token_large", 5, false)]
    public async Task A_commit_cancelled_while_it_is_written_to_the_disk_never_reports_Unavailable(string name, int halfStatements, bool administrator)
    {
        await using var gate = await GateAsync();
        var aim = new CancelAim();
        for (var round = 1; round <= Rounds; round++)
        {
            var store = $"{name}_{round}";
            Exception? failure = null;
            await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                var decisions = Enumerable.Range(1, halfStatements).Select(n => new LatticePersistenceDecision(ProviderWrites.Admission((byte)n),
                    new[] { (byte)n }, new ReadOnlySequence<byte>(new byte[Transfer.LargeGroupBytes / 2]))).ToArray();
                failure = await CancelledAsync(gate, aim, store, "commit", administrator ? null : attempt,
                    () => session.CommitAsync(0, halfStatements, new byte[] { 1 }, decisions, ProgressReports.Ignored, attempt.Token).AsTask());
            }, create: true);

            var stored = await StoreChange.StoredAsync(gate, store, "commit");
            Assert.False(stored > 0 && failure is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"Round {round}: the store holds the {stored} receipts of a commit that was told as {failure}");
            if (stored > 0 && failure is not null)
            {
                Assert.True(administrator || failure.InnerException is OperationCanceledException, $"The token did not end the call: {failure}");
                Assert.True(!administrator || StoreChange.StatementOf(failure) is null, "The driver names a statement for an error after the COMMIT.");
                return;
            }

            aim.Missed(early: stored == 0);
        }

        Assert.Fail($"No cancel met a commit on its way to the disk in {Rounds} rounds.");
    }

    // The checkpoint tries again after either answer, but Unavailable is the store's word that nothing changed here too.
    [PostgreSqlTheory]
    [InlineData("save", 1)]
    [InlineData("save", 5)]
    [InlineData("move", 0)]
    public async Task A_save_or_a_move_of_the_base_cancelled_while_it_is_written_to_the_disk_never_reports_Unavailable(string call, int halfStatements)
    {
        await using var gate = await GateAsync();
        var aim = new CancelAim();
        for (var round = 1; round <= Rounds; round++)
        {
            var store = $"{call}_{halfStatements}_{round}";
            Exception? failure = null;
            var stored = 0L;
            var counted = 0L;
            await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
            {
                await StoreChange.PrepareAsync(session, call, token);
                var transactions = await StoreChange.BaseTransactionsAsync(gate, store);
                failure = await CancelledAsync(gate, aim, store, call, null, () => StoreChange.SendAsync(session, call, halfStatements, token));
                stored = await StoreChange.StoredAsync(gate, store, call);
                counted = await StoreChange.BaseTransactionsAsync(gate, store) - transactions;

                // The store may count one transaction of the base more than the session saw confirmed: the session goes on.
                Assert.True(await ProviderFailures.ConfirmAsync(session, token));
                await StoreChange.SendAsync(session, call, halfStatements, token);
            }, create: true);

            Assert.False(stored > 0 && failure is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"Round {round}: the store holds a {call} that was told as {failure}");
            if (stored > 0 && failure is not null)
            {
                Assert.True(StoreChange.StatementOf(failure) is null, "The driver names a statement for an error after the COMMIT.");

                // The connection of the base, which is a transaction of its own, and the call.
                Assert.Equal(2, counted);
                return;
            }

            aim.Missed(early: stored == 0);
        }

        Assert.Fail($"No cancel met a {call} on its way to the disk in {Rounds} rounds.");
    }

    [PostgreSqlFact]
    public async Task A_write_that_reported_Unavailable_after_an_administrator_cancelled_its_commit_is_not_there_after_the_next_open()
    {
        await using var gate = await GateAsync();
        var aim = new CancelAim();
        for (var round = 1; round <= Rounds; round++)
        {
            var store = $"master_{round}";
            Exception? told;
            Exception? next;
            LatticeDatabaseStateEnum state;
            var watched = new WatchedProvider(database.Provider(store), 0);
            await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store, provider: watched)))
            {
                var items = master.Set("Item");
                told = await CancelledAsync(gate, aim, store, "commit", null, () => items.InsertAsync(Item(items, 2, 2)).AsTask());
                next = await Record.ExceptionAsync(() => items.InsertAsync(Item(items, 3, 3)).AsTask().WaitAsync(TestWait.Bound));
                state = master.State;
            }

            var there = (await StoredAsync(database.ConnectionString, store)).ContainsKey(2);
            Assert.False(there && told is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"Round {round}: the write is in the store. It was told as {told}\nThe next write: {next?.ToString() ?? "succeeded"}\nThe master: {state}");
            if (there && (await watched.First.WaitAsync(TestWait.Bound)).Failure is not null)
            {
                Assert.Null(next);
                return;
            }

            aim.Missed(early: !there);
        }

        Assert.Fail($"No cancel met a commit on its way to the disk in {Rounds} rounds.");
    }

    // The engine settles the unknown outcome by the receipt, so the caller hears of a success.
    [PostgreSqlFact]
    public async Task A_write_above_2_MiB_cancelled_once_its_commit_stands_is_told_as_successful_and_is_stored_once()
    {
        await using var gate = await GateAsync();
        var aim = new CancelAim();
        for (var round = 1; round <= Rounds; round++)
        {
            var store = $"master_large_{round}";
            var watched = new WatchedProvider(database.Provider(store), Transfer.LargeGroupBytes);
            await using (var master = await LatticeDatabase.OpenAsync(Blobs.Options(watched)))
            {
                var blobs = master.Set("Blob");
                await blobs.InsertAsync(Blobs.Blob(blobs, 1, 1));
                var told = await CancelledAsync(gate, aim, store, "commit", null,
                    () => blobs.InsertAsync(Blobs.Blob(blobs, 2, Transfer.LargeGroupBytes + Transfer.Margin)).AsTask());
                var failed = (await watched.First.WaitAsync(TestWait.Bound)).Failure is not null;
                if (!failed || await StoreChange.StoredAsync(gate, store, "commit") < 2)
                {
                    aim.Missed(early: failed);
                    continue;
                }

                Assert.Null(told);
                Assert.Equal(1, watched.Calls);
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                await blobs.InsertAsync(Blobs.Blob(blobs, 3, 1));
            }

            Assert.Equal(3, await StoreChange.StoredAsync(gate, store, "commit"));
            await using var reopened = await LatticeDatabase.OpenAsync(Blobs.Options(database.Provider(store)));
            Assert.Equal([1L, 2L, 3L], reopened.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")).Order());
            return;
        }

        Assert.Fail($"No cancel met a commit on its way to the disk in {Rounds} rounds.");
    }

    // Cancels the call, which makes the change given (StoreChange), at its COMMIT, as far from the end of its last trigger as
    // the aim says, by the token given or, without one, as an administrator does, and returns what the call reported; null
    // when it succeeded. A token can end the call while the server still writes the commit, so it returns once the server is
    // done with it: what the store holds then is the outcome.
    private static async Task<Exception?> CancelledAsync(NpgsqlConnection gate, CancelAim aim, string store, string change,
        CancellationTokenSource? attempt, Func<Task> call)
    {
        var (table, rows) = StoreChange.RowsOf(change);
        await ExecuteAsync(gate, $"""
            CREATE FUNCTION {store}.wait_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock_shared({Gate}); RETURN NEW; END $$;
            CREATE CONSTRAINT TRIGGER wait_at_commit AFTER {rows} ON {store}.{table}
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.wait_at_commit();
            SELECT pg_advisory_lock({Gate})
            """);
        var called = call();
        var backend = 0;
        await using (var waiting = new NpgsqlCommand("SELECT pid FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid))", gate))
        {
            await Eventually.HoldsAsync(async limit =>
            {
                backend = await waiting.ExecuteScalarAsync(limit) as int? ?? 0;
                return backend != 0;
            }, "The commit did not wait at its end.");
        }

        // The server counts the time of its own cancel, and the lead that the gate gives to one that has a way to go.
        var end = attempt is null ? $"; SELECT pg_sleep({aim.Wait} / 1000.0); SELECT pg_cancel_backend({backend})" : "";
        var opening = ExecuteAsync(gate, $"SELECT pg_sleep({aim.Lead} / 1000.0); SELECT pg_advisory_unlock({Gate}){end}");
        if (attempt is not null)
        {
            await Task.Delay(aim.Wait);
            attempt.Cancel();
        }

        await opening;
        var reported = await Record.ExceptionAsync(() => called.WaitAsync(TestWait.Bound));
        await using var writing = new NpgsqlCommand($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {backend} AND state = 'active')", gate);
        await Eventually.HoldsAsync(async limit => await writing.ExecuteScalarAsync(limit) is false, "The server did not end the commit.");
        return reported;
    }

    // A connection of the probe to a database whose sessions wait 100 ms before they write a commit to the disk, and log
    // the duration of each statement, as log_min_duration_statement does for the slow ones of a server in production.
    private async Task<NpgsqlConnection> GateAsync()
    {
        var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(gate, $"""
            ALTER DATABASE {gate.Database} SET commit_delay = 100000;
            ALTER DATABASE {gate.Database} SET commit_siblings = 0;
            ALTER DATABASE {gate.Database} SET log_min_duration_statement = 0
            """);
        return gate;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
