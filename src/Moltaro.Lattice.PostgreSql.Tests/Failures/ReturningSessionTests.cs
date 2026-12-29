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

    // The other open holds the lock and has not advanced the number yet, so the store is still that of this session.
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
                    var told = await Assert.ThrowsAsync<LatticeException>(() => session.ConfirmLeadershipAsync(token).AsTask());
                    Assert.Equal(LatticeErrorEnum.Unavailable, told.Error);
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
