using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A session that takes its store back on a new connection: the transaction with which it does, what it leaves alone, and that
// a commit after it is as ordinary as before.
public sealed class ReturningSessionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_commit_of_a_session_that_took_its_store_back_is_one_transaction()
    {
        const string Store = "one_transaction";
        await ProviderWrites.InSessionAsync(database.Provider(Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            Assert.True(await database.EndLeadershipAsync(Store));
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            // The transaction that wrote the receipt is the last one that wrote the control row.
            await CommitAsync(session, 2, token);
            Assert.True(await database.AskAsync<bool>($"""
                SELECT c.xmin = r.xmin AND j.xmin = r.xmin
                FROM {Store}.control c, {Store}.receipts r JOIN {Store}.journal_0 j USING (operation_id) WHERE r.sequence = 2
                """));
        }, create: true);
    }

    // The store answers and is still the session's own, and has not taken the transaction that would confirm what it holds. The
    // driver ends the connection with the error of a full disk, and leaves it open with the other.
    [PostgreSqlTheory]
    [InlineData("refused_full", PostgresErrorCodes.DiskFull)]
    [InlineData("refused_other", PostgresErrorCodes.RaiseException)]
    public async Task A_session_whose_store_refuses_the_transaction_that_takes_it_back_is_in_doubt_until_the_store_accepts_it(string store, string code)
    {
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, "commit", RefusedAtEnum.ControlRow, code: code);
            Assert.True(await database.EndLeadershipAsync(store));

            for (var question = 0; question < 3; question++)
            {
                var told = await Record.ExceptionAsync(() => ProviderFailures.ConfirmAsync(session, token));
                Assert.True(told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome },
                    $"The leadership that the store refused to confirm was told as {told?.ToString() ?? "an answer"}.");
            }

            await refusal.LiftAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            await CommitAsync(session, 2, token);
        }, create: true);
    }

    // The number becomes that of another master once the session has found it unchanged and before its transaction reads it. That
    // master has the store then, and nothing is in doubt. With the same count of opens, the random half tells the two apart, and
    // that of the other can be the lower one.
    [PostgreSqlTheory]
    [InlineData("taken_higher", 1)]
    [InlineData("taken_lower", -1)]
    public async Task A_session_whose_store_another_master_takes_while_it_takes_it_back_has_lost_it_and_writes_nothing_there(string store, int apart)
    {
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            Assert.True(await database.EndLeadershipAsync(store));
            var written = await ControlRowAsync(store);

            await gate.ChangeAsync($"UPDATE {store}.leadership SET number = number + {apart}");
            var question = session.ConfirmLeadershipAsync(token).AsTask();
            await gate.UntilHeldAsync(question);
            await gate.CommitAsync();

            Assert.False(await question);
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            Assert.Equal(written, await ControlRowAsync(store));
            var lost = await Assert.ThrowsAsync<LatticeException>(() => CommitAsync(session, 2, token));
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lost.Error);
        }, create: true, nonce: 5);
    }

    // The reply of the third commit is lost, and the store then fails over to a standby that lacks the second one, which the
    // session saw confirmed.
    [PostgreSqlFact]
    public async Task A_session_in_doubt_whose_store_lost_a_confirmed_commit_does_not_lead_and_changes_nothing_in_that_store()
    {
        const string Store = "lost_in_doubt";
        await using var standby = new Standby(database.ConnectionString, Store);
        await using var proxy = new NetworkProxy(standby.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            await standby.KeepAsync();
            await CommitAsync(session, 2, token);

            proxy.DropRepliesOfLast();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var unheard = CommitAsync(session, 3, attempt.Token);
            await Eventually.HoldsAsync(async _ => await database.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts") == 3,
                "The commit did not reach the store.");
            await attempt.CancelAsync();
            var told = await Assert.ThrowsAsync<LatticeException>(() => unheard);
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, told.Error);

            await standby.FailOverAsync();
            var held = await ValuesAsync(Store);

            for (var question = 0; question < 3; question++)
            {
                Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            }

            Assert.Equal(held, await ValuesAsync(Store));
        }, create: true);
    }

    // The store fails over to a standby that lacks the open of the session, so that it carries an earlier number.
    [PostgreSqlFact]
    public async Task A_session_whose_store_lost_its_open_does_not_lead()
    {
        const string Store = "lost_open";
        await using var standby = new Standby(database.ConnectionString, Store);
        var provider = new LatticePostgreSqlProvider(standby.ConnectionString, Store);
        await ProviderWrites.InSessionAsync(provider, (session, token) => CommitAsync(session, 1, token), create: true);
        await standby.KeepAsync();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await standby.FailOverAsync();

            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            var lost = await Assert.ThrowsAsync<LatticeException>(() => CommitAsync(session, 2, token));
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lost.Error);
        });
    }

    // The server process of the earlier connection waits, and so does not notice that its client is gone. It has the whole
    // commit, which it carries out once it can.
    [PostgreSqlFact]
    public async Task A_session_whose_own_earlier_process_still_carries_out_a_commit_leaves_it_alone_and_does_not_call_the_store_unconfirmed()
    {
        const string Store = "own_process";
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            await gate.HoldAsync($"{Store}.receipts");
            var unheard = CommitAsync(session, 2, token);
            var process = await gate.UntilHeldAsync(unheard);
            proxy.Cut();
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => unheard)).Error);
            proxy.Restore();

            for (var question = 0; question < 3; question++)
            {
                await ExpectToldAsync(session, LatticeErrorEnum.Unavailable, token);
                Assert.Equal(process, (await database.LeadershipBackendAsync(Store)).Pid);
            }

            await gate.ReleaseAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(2).OperationId, token));
            await CommitAsync(session, 3, token);
        }, create: true);
    }

    // The server gives the lock, and the call ends before the answer arrives.
    [PostgreSqlFact]
    public async Task A_session_that_never_heard_that_it_got_the_store_ends_its_process_that_holds_it_and_leads_again()
    {
        const string Store = "unheard_lock";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            Assert.True(await database.EndLeadershipAsync(Store));

            // The answer names its column after the function.
            proxy.HoldRepliesFrom("pg_try_advisory_lock");
            await EndUnheardAsync(session, proxy, () => proxy.HeldReplies == 1, token);
            Assert.True(await database.StoreLockHeldAsync(Store));

            await ExpectEndsItsProcessAndLeadsAsync(session, Store, token);
            await CommitAsync(session, 2, token);
        }, create: true);
    }

    // As with an old primary beside the promoted standby. A schema of the same name and another OID has a lock of its own, as
    // the store has on another server.
    [PostgreSqlFact]
    public async Task A_session_ends_its_process_that_holds_the_store_also_after_it_took_the_lock_on_another_server()
    {
        const string Store = "two_servers";
        await using var servers = await StoreGate.OpenAsync(database.ConnectionString);
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);

            // Held from before the question on: the answer could otherwise be there before the connection is held.
            proxy.StallLast();
            await EndUnheardAsync(session, proxy, () => proxy.HeldBytes > 0, token);

            await servers.ChangeAsync($"""
                ALTER SCHEMA {Store} RENAME TO {Store}_away;
                CREATE SCHEMA {Store};
                CREATE TABLE {Store}.leadership AS TABLE {Store}_away.leadership;
                CREATE TABLE {Store}.control AS TABLE {Store}_away.control;
                CREATE TABLE {Store}.base_position AS TABLE {Store}_away.base_position
                """);
            await servers.CommitAsync();
            await StoreRefusal.OfAsync(database.ConnectionString, Store, "commit", RefusedAtEnum.ControlRow);
            await ExpectToldAsync(session, LatticeErrorEnum.IndeterminateOutcome, token);
            await servers.ChangeAsync($"DROP SCHEMA {Store} CASCADE; ALTER SCHEMA {Store}_away RENAME TO {Store}");
            await servers.CommitAsync();
            Assert.True(await database.StoreLockHeldAsync(Store));

            await ExpectEndsItsProcessAndLeadsAsync(session, Store, token);
            await CommitAsync(session, 2, token);
        }, create: true);
    }

    // The store went back to its state before the last two opens, and another master opened it there. The count in its number is
    // an earlier one, so it does not say that this session has lost its store, and no standby is what it waits for.
    [PostgreSqlFact]
    public async Task A_session_whose_restored_store_another_master_leads_is_told_each_time_that_the_store_is_held()
    {
        const string Store = "restored_and_led";
        await using var standby = new Standby(database.ConnectionString, Store);
        var provider = new LatticePostgreSqlProvider(standby.ConnectionString, Store);
        await ProviderWrites.InSessionAsync(provider, (session, token) => CommitAsync(session, 1, token), create: true);
        await standby.KeepAsync();
        await ProviderWrites.InSessionAsync(provider, (_, _) => Task.CompletedTask);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await standby.FailOverAsync();
            var other = await database.Provider(Store).OpenAsync(null, AnyCatalog.Accepted, 0, token);
            for (var question = 0; question < 3; question++)
            {
                await ExpectToldAsync(session, LatticeErrorEnum.Unavailable, token);
            }

            await CommitAsync(other, 2, token);
            await other.CloseAsync(token);
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
        });
    }

    // The other open holds the lock and has not advanced the number yet, so the store is still that of this session, and no
    // answer says that it is lost. That open may itself wait for a synchronous standby.
    [PostgreSqlFact]
    public async Task A_session_that_returns_while_another_master_opens_leaves_the_process_of_that_master_alone()
    {
        const string Store = "foreign_open";
        var provider = database.Provider(Store);
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            Assert.True(await database.EndLeadershipAsync(Store));

            // The open reads the catalog between the two, and no question of a session does.
            await gate.HoldAsync($"{Store}.catalog");
            var opening = provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask();
            try
            {
                await gate.UntilHeldAsync(opening);
                for (var question = 0; question < 3; question++)
                {
                    var told = await ExpectToldAsync(session, LatticeErrorEnum.IndeterminateOutcome, token);
                    Assert.Contains("opening", told.Message, StringComparison.Ordinal);
                }
            }
            finally
            {
                await gate.ReleaseAsync();
                await Record.ExceptionAsync(() => opening);
            }

            var other = await opening;
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            await CommitAsync(other, 2, token);
            await other.CloseAsync(token);
        }, create: true);
    }

    // Ends the connection of the session's next question once the condition holds, without the server learning of it: the
    // process there goes on with what it holds. The condition says that the proxy holds the question or its answer, so that the
    // question cannot end before.
    private static async Task EndUnheardAsync(ILatticePersistenceSession session, NetworkProxy proxy, Func<bool> when, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var unheard = session.ConfirmLeadershipAsync(attempt.Token).AsTask();
        await Eventually.HoldsAsync(when, "The question did not come to the point where it is to end.");
        proxy.StallLast();
        await attempt.CancelAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => unheard);
        proxy.Restore();
    }

    private static async Task<LatticeException> ExpectToldAsync(ILatticePersistenceSession session, LatticeErrorEnum error, CancellationToken token)
    {
        var told = await Assert.ThrowsAsync<LatticeException>(() => session.ConfirmLeadershipAsync(token).AsTask());
        Assert.Equal(error, told.Error);
        return told;
    }

    // The question that meets the process ends it and says that the store is held; the one after the end of the process leads.
    private async Task ExpectEndsItsProcessAndLeadsAsync(ILatticePersistenceSession session, string store, CancellationToken token)
    {
        await ExpectToldAsync(session, LatticeErrorEnum.Unavailable, token);
        await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), "The earlier process of the session still holds its store.");
        Assert.True(await session.ConfirmLeadershipAsync(token));
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, byte write, CancellationToken token) =>
        Assert.Equal((ulong)write, await session.CommitAsync(write - 1UL, write, new[] { write },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    // Every value of the row that each commit writes, the leadership number and how many receipts there are.
    private Task<string> ValuesAsync(string store) => database.AskAsync<string>($"""
        SELECT concat_ws(' ', c, (SELECT number FROM {store}.leadership), (SELECT count(*) FROM {store}.receipts)) FROM {store}.control c
        """);

    // The version of the row that every commit writes: the transaction that wrote it, and its place.
    private Task<string> ControlRowAsync(string store) => database.AskAsync<string>($"SELECT concat(xmin, ' ', ctid) FROM {store}.control");
}
