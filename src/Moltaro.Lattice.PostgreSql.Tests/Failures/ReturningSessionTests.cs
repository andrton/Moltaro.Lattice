using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// What a session that takes its leadership back on a new connection writes, and whom it leaves alone.
public sealed class ReturningSessionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_session_with_nothing_in_doubt_writes_nothing_when_it_returns_and_each_commit_is_one_transaction()
    {
        const string Store = "nothing_in_doubt";
        await ProviderWrites.InSessionAsync(database.Provider(Store), async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            var written = await ControlRowAsync(Store);
            Assert.True(await database.EndLeadershipAsync(Store));

            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.Equal(written, await ControlRowAsync(Store));

            // The transaction that wrote the receipt is the last one that wrote the row.
            await CommitAsync(session, 2, token);
            Assert.True(await AskAsync<bool>($"""
                SELECT c.xmin = r.xmin AND j.xmin = r.xmin
                FROM {Store}.control c, {Store}.receipts r JOIN {Store}.journal_0 j USING (operation_id) WHERE r.sequence = 2
                """));
        }, create: true);
    }

    // The reply of the third commit is lost, and the store then fails over to a standby that lacks the second one, which the
    // session saw confirmed.
    [PostgreSqlFact]
    public async Task A_session_in_doubt_whose_store_lost_a_confirmed_commit_does_not_lead_and_writes_nothing_to_that_store()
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
            await Eventually.HoldsAsync(async _ => await AskAsync<long>($"SELECT count(*) FROM {Store}.receipts") == 3, "The commit did not reach the store.");
            await attempt.CancelAsync();
            var told = await Assert.ThrowsAsync<LatticeException>(() => unheard);
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, told.Error);

            await standby.FailOverAsync();
            var written = await ControlRowAsync(Store);

            for (var question = 0; question < 3; question++)
            {
                Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            }

            Assert.Equal(written, await ControlRowAsync(Store));
        }, create: true);
    }

    // The other open holds the lock and has not advanced the number yet, so the store is still that of this session.
    [PostgreSqlFact]
    public async Task A_session_that_returns_while_another_master_opens_leaves_the_process_of_that_master_alone()
    {
        const string Store = "foreign_open";
        var provider = database.Provider(Store);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await CommitAsync(session, 1, token);
            Assert.True(await database.EndLeadershipAsync(Store));

            using var checking = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var opening = OwnThread.Run(() => provider.OpenAsync(null, _ =>
            {
                checking.Set();
                release.Wait(token);
            }, 0, token));
            try
            {
                Assert.True(checking.Wait(TestWait.Bound, token));
                for (var question = 0; question < 3; question++)
                {
                    var told = await Assert.ThrowsAsync<LatticeException>(() => session.ConfirmLeadershipAsync(token).AsTask());
                    Assert.Equal(LatticeErrorEnum.Unavailable, told.Error);
                }
            }
            finally
            {
                release.Set();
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

    // The version of the row that every commit writes: the transaction that wrote it, and its place.
    private Task<string> ControlRowAsync(string store) => AskAsync<string>($"SELECT concat(xmin, ' ', ctid) FROM {store}.control");

    private async Task<T> AskAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var ask = new NpgsqlCommand(sql, connection);
        return (T)(await ask.ExecuteScalarAsync())!;
    }
}
