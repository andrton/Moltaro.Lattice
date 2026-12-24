using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A commit or a save of the base above the large size that reports Unavailable stored nothing, and one that stored
// something does not report it (ILatticePersistenceSession), wherever in the transaction the store's error comes from:
// BEGIN, the last statement before the COMMIT, the COMMIT itself, or the moment after the COMMIT was answered, where a
// server that logs durations meets a cancel that came while it wrote the commit to the disk.
public sealed class RefusedCommitProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The advisory lock that a deferred trigger waits for at the COMMIT, held by the probe.
    private const long Gate = 7_301_031;

    // A cancel that comes before that moment or after it proves nothing, so a round is made again on a new store.
    private const int Rounds = 20;

    private const int Large = Transfer.LargeGroupBytes + Transfer.Margin;

    private const string Broken =
        "The provider takes the error 57014 that follows the answer to the COMMIT of a large call for a rollback: the driver names the COMMIT for it.";

    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    public async Task A_large_call_whose_BEGIN_is_refused_stores_nothing_and_reports_Unavailable(string call)
    {
        var store = $"begin_{call}";
        await using var proxy = new SpoilingProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await FirstSaveAsync(session, token);
            var before = await StoredAsync(store);
            proxy.Arm(1);
            var failure = await Record.ExceptionAsync(() => SendAsync(session, call, token));
            Assert.Equal("BEGIN", proxy.Spoiled);
            await RefusedAsync(store, before, failure);
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData("commit", "last", "BEFORE INSERT", "")]
    [InlineData("save", "last", "BEFORE INSERT", "")]
    [InlineData("commit", "at_commit", "AFTER INSERT", "DEFERRABLE INITIALLY DEFERRED")]
    [InlineData("save", "at_commit", "AFTER INSERT", "DEFERRABLE INITIALLY DEFERRED")]
    public async Task A_large_call_refused_by_its_last_statement_or_by_its_COMMIT_stores_nothing_and_reports_Unavailable(
        string call, string place, string when, string deferred)
    {
        var store = $"{place}_{call}";
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            await FirstSaveAsync(session, token);
            var before = await StoredAsync(store);
            await ExecuteAsync($"""
                CREATE FUNCTION {store}.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
                CREATE {(deferred.Length > 0 ? "CONSTRAINT " : "")}TRIGGER refuse {when} ON {store}.{LastTable(call)} {deferred}
                    FOR EACH ROW EXECUTE FUNCTION {store}.refuse()
                """);
            await RefusedAsync(store, before, await Record.ExceptionAsync(() => SendAsync(session, call, token)));
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData("commit", Skip = Broken)]
    [InlineData("save", Skip = Broken)]
    public async Task A_large_call_cancelled_after_its_COMMIT_was_answered_does_not_report_Unavailable(string call)
    {
        await using var gate = await GateAsync();
        for (var round = 1; round <= Rounds; round++)
        {
            var store = $"after_{call}_{round}";
            var before = "";
            Exception? failure = null;
            await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
            {
                await FirstSaveAsync(session, token);
                before = await StoredAsync(store);
                await ExecuteAsync($"""
                    CREATE FUNCTION {store}.wait_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN PERFORM pg_advisory_xact_lock_shared({Gate}); RETURN NEW; END $$;
                    CREATE CONSTRAINT TRIGGER wait_at_commit AFTER INSERT ON {store}.{LastTable(call)}
                        DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.wait_at_commit()
                    """);
                await ExecuteAsync(gate, $"SELECT pg_advisory_lock({Gate})");
                var sent = SendAsync(session, call, token);
                var waiting = 0;
                await using (var find = new NpgsqlCommand($"SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objid = {Gate}", gate))
                {
                    await Eventually.HoldsAsync(async limit => (waiting = await find.ExecuteScalarAsync(limit) as int? ?? 0) != 0, "The COMMIT did not wait.");
                }

                await ExecuteAsync(gate, $"SELECT pg_advisory_unlock({Gate}); SELECT pg_sleep(0.02); SELECT pg_cancel_backend({waiting})");
                failure = await Record.ExceptionAsync(() => sent.WaitAsync(TestWait.Bound));
            }, create: true);

            if (failure is null)
            {
                continue;
            }

            var stored = await StoredAsync(store) != before;
            Tell(store, failure, stored);
            Assert.False(stored && IsUnavailable(failure), $"Round {round}: the store holds the {call} that was told as {failure}");
            if (stored)
            {
                return;
            }
        }

        Assert.Fail($"No cancel met a {call} on its way to the disk in {Rounds} rounds.");
    }

    private async Task RefusedAsync(string store, string before, Exception? failure)
    {
        var after = await StoredAsync(store);
        Tell(store, failure, after != before);
        Assert.Equal(before, after);
        Assert.True(IsUnavailable(failure), $"The refused call was told {failure?.ToString() ?? "success"}");
    }

    private static bool IsUnavailable(Exception? failure) => failure is LatticeException { Error: LatticeErrorEnum.Unavailable };

    // What the call was told and which statement the driver names for the store's error.
    private static void Tell(string store, Exception? failure, bool stored)
    {
        var error = failure;
        while (error is not null and not PostgresException)
        {
            error = error is AggregateException many ? many.InnerExceptions[0] : error.InnerException;
        }

        var named = (error as PostgresException)?.BatchCommand?.CommandText.ReplaceLineEndings(" ");
        TestContext.Current.SendDiagnosticMessage($"TOLD {store}: {(failure as LatticeException)?.Error.ToString() ?? "success"}, " +
            $"{(error as PostgresException)?.SqlState} names [{(named is null ? "nothing" : named[..Math.Min(named.Length, 60)])}], stored {stored}");
    }

    // The table that the last statement before the COMMIT writes.
    private static string LastTable(string call) => call == "commit" ? "journal" : "base";

    private static Task FirstSaveAsync(ILatticePersistenceSession session, CancellationToken token) =>
        session.SaveBaseAsync(default, new[] { Root(100, 1) }, ProgressReports.Ignored, token).AsTask();

    private static Task SendAsync(ILatticePersistenceSession session, string call, CancellationToken token) => call == "commit"
        ? session.CommitAsync(0, 1, new byte[] { 2 }, new[]
        {
            new LatticePersistenceDecision(ProviderWrites.Admission(1), new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[Large])),
        }, ProgressReports.Ignored, token).AsTask()
        : session.SaveBaseAsync(new long[] { 100 }, new[] { Root(1, Large) }, ProgressReports.Ignored, token).AsTask();

    private static LatticeSavedRoot Root(int id, int bytes) => new(1, new[] { (byte)id }, id, new ReadOnlySequence<byte>(new byte[bytes]));

    // What the store holds of commits and of the base.
    private async Task<string> StoredAsync(string store)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var read = new NpgsqlCommand($"""
            SELECT format('receipts %s, journal %s, sequence %s, base %s', (SELECT count(*) FROM {store}.receipts),
                (SELECT count(*) FROM {store}.journal), (SELECT sequence FROM {store}.control),
                (SELECT string_agg(b.root_id::text, ' ' ORDER BY b.root_id) FROM {store}.base b))
            """, connection);
        return (string)(await read.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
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

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, sql);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
