using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Unavailable means that nothing of a commit took effect, by the store's own word (ILatticePersistenceSession). An error
// that PostgreSQL reports for the COMMIT is not always that word. A cancel that arrives while the commit is written to
// the disk stays pending until the transaction has committed, and a server that logs the duration of the COMMIT meets it
// there: it answers "COMMIT" and then the error 57014. The probe holds the server at that moment (HeldFlush) and sends the
// cancel then.
[Collection<HeldServerCollection>]
public sealed class CommittedErrorProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The advisory lock that a deferred trigger on the receipts waits for at the COMMIT, held by the probe.
    private const long Gate = 7_301_030;

    [PostgreSqlTheory]
    [InlineData("admin_small", 1, true)]
    [InlineData("admin_large", 5, true)]
    [InlineData("token_small", 1, false)]
    [InlineData("token_large", 5, false)]
    public async Task A_commit_cancelled_while_it_is_written_to_the_disk_never_reports_Unavailable(string name, int halfStatements, bool administrator)
    {
        await using var gate = await GateAsync();
        Exception? failure = null;
        await ProviderWrites.InSessionAsync(database.Provider(name), async (session, token) =>
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var decisions = Enumerable.Range(1, halfStatements).Select(n => new LatticePersistenceDecision(ProviderWrites.Admission((byte)n),
                new[] { (byte)n }, new ReadOnlySequence<byte>(new byte[Transfer.LargeGroupBytes / 2]))).ToArray();
            failure = await CancelledAsync(gate, name, "commit", administrator ? null : attempt,
                () => session.CommitAsync(0, halfStatements, new byte[] { 1 }, decisions, ProgressReports.Ignored, attempt.Token).AsTask());
        }, create: true);

        var stored = await StoreChange.StoredAsync(gate, name, "commit");
        Assert.False(stored > 0 && failure is LatticeException { Error: LatticeErrorEnum.Unavailable },
            $"The store holds the {stored} receipts of a commit that was told as {failure}");
        ExpectAnErrorAfterTheCommit(stored, failure);
        Assert.True(administrator || failure!.InnerException is OperationCanceledException, $"The token did not end the call: {failure}");
        Assert.True(!administrator || StoreChange.StatementOf(failure) is null, "The driver names a statement for an error after the COMMIT.");
    }

    // The checkpoint tries again after either answer, but Unavailable is the store's word that nothing changed here too.
    [PostgreSqlTheory]
    [InlineData("save", 1)]
    [InlineData("save", 5)]
    [InlineData("move", 0)]
    public async Task A_save_or_a_move_of_the_base_cancelled_while_it_is_written_to_the_disk_never_reports_Unavailable(string call, int halfStatements)
    {
        await using var gate = await GateAsync();
        var store = $"{call}_{halfStatements}";
        Exception? failure = null;
        var stored = 0L;
        var counted = 0L;
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            await StoreChange.PrepareAsync(session, call, token);
            var transactions = await StoreChange.BaseTransactionsAsync(gate, store);
            failure = await CancelledAsync(gate, store, call, null, () => StoreChange.SendAsync(session, call, halfStatements, token));
            stored = await StoreChange.StoredAsync(gate, store, call);
            counted = await StoreChange.BaseTransactionsAsync(gate, store) - transactions;

            // The store may count one transaction of the base more than the session saw confirmed: the session goes on.
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await StoreChange.SendAsync(session, call, halfStatements, token);
        }, create: true);

        Assert.False(stored > 0 && failure is LatticeException { Error: LatticeErrorEnum.Unavailable },
            $"The store holds a {call} that was told as {failure}");
        ExpectAnErrorAfterTheCommit(stored, failure);
        Assert.True(StoreChange.StatementOf(failure) is null, "The driver names a statement for an error after the COMMIT.");

        // The connection of the base, which is a transaction of its own, and the call.
        Assert.Equal(2, counted);
    }

    [PostgreSqlFact]
    public async Task A_write_that_reported_Unavailable_after_an_administrator_cancelled_its_commit_is_not_there_after_the_next_open()
    {
        const string Store = "master";
        await using var gate = await GateAsync();
        Exception? told;
        Exception? next;
        LatticeDatabaseStateEnum state;
        var watched = new WatchedProvider(database.Provider(Store), 0);

        // An attempt whose time is up while the probe holds the server would end before the cancel.
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, Store, attempt: TestWait.Bound, provider: watched)))
        {
            var items = master.Set("Item");
            told = await CancelledAsync(gate, Store, "commit", null, () => items.InsertAsync(Item(items, 2, 2)).AsTask());
            next = await Record.ExceptionAsync(() => items.InsertAsync(Item(items, 3, 3)).AsTask().WaitAsync(TestWait.Bound));
            state = master.State;
        }

        var there = (await StoredAsync(database.ConnectionString, Store)).ContainsKey(2);
        Assert.False(there && told is LatticeException { Error: LatticeErrorEnum.Unavailable },
            $"The write is in the store. It was told as {told}\nThe next write: {next?.ToString() ?? "succeeded"}\nThe master: {state}");
        ExpectAnErrorAfterTheCommit(there ? 1 : 0, (await watched.First.WaitAsync(TestWait.Bound)).Failure);
        Assert.Null(next);
    }

    // The engine settles the unknown outcome by the receipt, so the caller hears of a success.
    [PostgreSqlFact]
    public async Task A_write_above_2_MiB_cancelled_once_its_commit_stands_is_told_as_successful_and_is_stored_once()
    {
        const string Store = "master_large";
        await using var gate = await GateAsync();
        var watched = new WatchedProvider(database.Provider(Store), Transfer.LargeGroupBytes);

        // An attempt whose time is up during the hold would end before the cancel.
        await using (var master = await LatticeDatabase.OpenAsync(Blobs.Options(watched, attempt: TestWait.Bound)))
        {
            var blobs = master.Set("Blob");
            await blobs.InsertAsync(Blobs.Blob(blobs, 1, 1));
            var told = await CancelledAsync(gate, Store, "commit", null,
                () => blobs.InsertAsync(Blobs.Blob(blobs, 2, Transfer.LargeGroupBytes + Transfer.Margin)).AsTask());
            ExpectAnErrorAfterTheCommit(await StoreChange.StoredAsync(gate, Store, "commit") - 1, (await watched.First.WaitAsync(TestWait.Bound)).Failure);
            Assert.Null(told);
            Assert.Equal(1, watched.Calls);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            await blobs.InsertAsync(Blobs.Blob(blobs, 3, 1));
        }

        Assert.Equal(3, await StoreChange.StoredAsync(gate, Store, "commit"));
        await using var reopened = await LatticeDatabase.OpenAsync(Blobs.Options(database.Provider(Store)));
        Assert.Equal([1L, 2L, 3L], reopened.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")).Order());
    }

    // The moment the probe is for: the server keeps the change and reports the cancel.
    private static void ExpectAnErrorAfterTheCommit(long stored, Exception? failure)
    {
        Assert.True(stored > 0, $"The cancel ended the commit, which the store does not hold: {failure}");
        Assert.True(failure is not null, "The server did not report the cancel after the commit.");
    }

    // Cancels the call, which makes the change given (StoreChange), while the server holds its commit at the write to the
    // disk, by the token given or, without one, as an administrator does, and returns what the call reported; null when it
    // succeeded. A token can end the call while the server still writes the commit, so it returns once the server is done
    // with it: what the store holds then is the outcome.
    private async Task<Exception?> CancelledAsync(NpgsqlConnection gate, string store, string change,
        CancellationTokenSource? attempt, Func<Task> call)
    {
        var (table, rows) = StoreChange.RowsOf(change);

        // The wait is free of the lock timeout of the connection for the base, which would roll the change back after a
        // second: to hold the server can take longer.
        await ExecuteAsync(gate, $"""
            CREATE FUNCTION {store}.wait_at_commit() RETURNS trigger LANGUAGE plpgsql SET lock_timeout = 0 AS $$
            BEGIN PERFORM pg_advisory_xact_lock_shared({Gate}); RETURN NEW; END $$;
            CREATE CONSTRAINT TRIGGER wait_at_commit AFTER {rows} ON {store}.{table}
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.wait_at_commit();
            SELECT pg_advisory_lock({Gate})
            """);
        var called = call();
        int backend;
        try
        {
            backend = await CancelAtTheDiskAsync(gate, attempt);
        }
        catch
        {
            // The session closes once its commit has ended, which would wait for the gate.
            await Record.ExceptionAsync(() => ExecuteAsync(gate, "SELECT pg_advisory_unlock_all()"));
            throw;
        }

        var reported = await Eventually.EndsAsync(called);
        await using var writing = new NpgsqlCommand($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {backend} AND state = 'active')", gate);
        await Eventually.HoldsAsync(async limit => await writing.ExecuteScalarAsync(limit) is false, "The server did not end the commit.");
        return reported;
    }

    // Lets the commit that waits for the gate go on to the disk, where the server holds it, and sends the cancel then.
    // Returns its backend.
    private async Task<int> CancelAtTheDiskAsync(NpgsqlConnection gate, CancellationTokenSource? attempt)
    {
        var backend = 0;
        await using var waiting = new NpgsqlCommand("SELECT pid FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid))", gate);
        await Eventually.HoldsAsync(async limit =>
        {
            backend = await waiting.ExecuteScalarAsync(limit) as int? ?? 0;
            return backend != 0;
        }, "The commit did not wait at its end.");

        // Held only now: a large change writes to the disk before its COMMIT too.
        await using var held = await HeldFlush.TakeAsync(database.ConnectionString);
        await ExecuteAsync(gate, $"SELECT pg_advisory_unlock({Gate})");
        await Eventually.HoldsAsync(limit => held.HoldsAsync(backend, limit), "The commit did not wait to be written to the disk.");
        if (attempt is null)
        {
            await ExecuteAsync(gate, $"SELECT pg_cancel_backend({backend})");
        }
        else
        {
            attempt.Cancel();
        }

        Assert.True(await held.HoldsAsync(backend, TestContext.Current.CancellationToken), "The commit did not wait until the cancel had come.");
        return backend;
    }

    // A connection of the probe to a database whose sessions log the duration of each statement, as
    // log_min_duration_statement does for the slow ones of a server in production.
    private async Task<NpgsqlConnection> GateAsync()
    {
        var gate = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => gate.OpenAsync(TestContext.Current.CancellationToken));
        await ExecuteAsync(gate, $"ALTER DATABASE {gate.Database} SET log_min_duration_statement = 0");
        return gate;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
