using Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The driver answers the token of a call with a cancel request on a connection of its own, which can reach the server after
// that call has ended. It changes the outcome of no later call. The proxy holds the request, and a lock on the receipts holds
// each call while it runs on the server, where a cancel meets it.
public sealed class LateCancelTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The driver waits this long for the end of its cancel request, and the call with it: far above what a commit takes.
    private const int CancelSeconds = 5;

    [PostgreSqlFact]
    public async Task A_write_during_which_the_cancel_of_an_earlier_write_arrives_is_stored()
    {
        const string Store = "write_behind";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = ConnectionString(proxy);
        var provider = new WitnessProvider(new LatticePostgreSqlProvider(connection, Store), () => proxy.Forwarded,
            TestWait.Bound, TestWait.Bound, database.ConnectionString, Store);

        await using (var master = await LatticeDatabase.OpenAsync(Options(connection, Store, attempt: TestWait.Bound, provider: provider)))
        {
            var items = master.Set("Item");
            await using var gate = await StoreGate.OpenAsync(database.ConnectionString);

            // The task of a write is wrapped, so that awaiting this does not await it.
            async Task<Task> HeldInsertAsync(int product)
            {
                await gate.HoldAsync($"{Store}.receipts");
                var insert = items.InsertAsync(Item(items, product, product)).AsTask();
                await gate.UntilHeldAsync(insert);
                return insert;
            }

            var fired = await HeldInsertAsync(1);
            proxy.HoldNext();
            provider.FireTokens();
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await gate.ReleaseAsync();
            await fired;

            var behind = await HeldInsertAsync(2);
            await proxy.ReleaseNextAsync();
            await gate.ReleaseAsync();
            await behind;

            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            await provider.TokensFiredAsync();
            Assert.Empty(provider.Violations);
        }

        Assert.Equal([1, 2], (await StoredAsync(database.ConnectionString, Store)).Keys.Order());
    }

    // A lookup changes nothing, and its cancel can come as late.
    [PostgreSqlFact]
    public async Task A_commit_during_which_the_cancel_of_an_earlier_lookup_arrives_succeeds()
    {
        const string Store = "commit_behind";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(ConnectionString(proxy), Store), async (session, token) =>
        {
            var admission = ProviderWrites.Admission(1);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            await gate.HoldAsync($"{Store}.receipts");
            var lookup = session.FindReceiptAsync(admission.OperationId, attempt.Token).AsTask();
            await gate.UntilHeldAsync(lookup);
            proxy.HoldNext();
            var cancelling = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await gate.ReleaseAsync();

            // However it ended, the session leads after it.
            await Record.ExceptionAsync(() => lookup);
            await cancelling;
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            await gate.HoldAsync($"{Store}.receipts");
            var commit = session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(admission) }, ProgressReports.Ignored, token).AsTask();
            await gate.UntilHeldAsync(commit);
            await proxy.ReleaseNextAsync();
            await gate.ReleaseAsync();

            Assert.Equal(1UL, await commit);
            Assert.NotNull(await session.FindReceiptAsync(admission.OperationId, token));
        }, create: true);
    }

    // Whichever call comes next, a late cancel finds nobody: the connection goes with the call, also when the call succeeded. The
    // proxy holds the answer until the driver has sent its request, so that the call can end well after its token has fired. A
    // move goes on after its own transaction: its second answer is the search for old partitions.
    [PostgreSqlTheory]
    [InlineData("leadership", false, 1)]
    [InlineData("removal", false, 1)]
    [InlineData("move", true, 1)]
    [InlineData("move", true, 2)]
    [InlineData("journal", true, 1)]
    public async Task A_call_whose_token_fired_takes_its_connection_with_it(string call, bool ofBase, int answer)
    {
        var store = $"dropped_{call}_{answer}";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString(proxy)) { ApplicationName = store };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, store), async (session, token) =>
        {
            // The commit is what a move and a read of the journal need. The save opens the connection of the base.
            await StoreChange.SendAsync(session, "commit", 1, token);
            await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
            var process = await ProcessAsync(store, ofBase);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);

            if (answer == 1)
            {
                proxy.HoldReplies();
            }
            else
            {
                proxy.HoldEndOfAnswer(answer);
            }

            var called = SendAsync(session, call, attempt.Token);
            await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The store did not answer the call.");
            proxy.HoldNext();
            var cancelling = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            proxy.ReleaseReplies();
            await Record.ExceptionAsync(() => called);
            await cancelling;

            await Eventually.HoldsAsync(async _ => !await database.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})"),
                $"The connection of the {call} is still there after the call.");
        }, create: true);
    }

    private static async Task SendAsync(ILatticePersistenceSession session, string call, CancellationToken token)
    {
        switch (call)
        {
            case "leadership":
                await session.ConfirmLeadershipAsync(token);
                break;
            case "journal":
                await foreach (var entry in session.ReadJournalAsync(0, 1, token))
                {
                    Assert.Equal(1UL, entry.Sequence);
                }

                break;
            default:
                await StoreChange.SendAsync(session, call, 1, token);
                break;
        }
    }

    // Encrypted, the held connection would wait for the answer to its negotiation and never send the cancel request.
    private static string ConnectionString(NetworkProxy proxy) => new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
    {
        Timeout = CancelSeconds,
        SslMode = SslMode.Disable,
        GssEncryptionMode = GssEncryptionMode.Disable,
    }.ConnectionString;

    // The process of the store that leads it, or the one of its base.
    private Task<int> ProcessAsync(string store, bool ofBase) => database.AskAsync<int>($"""
        SELECT pid FROM pg_stat_activity
        WHERE application_name = '{store}' AND datname = current_database()
            AND EXISTS (SELECT FROM pg_locks WHERE pg_locks.pid = pg_stat_activity.pid AND locktype = 'advisory') <> {ofBase}
        """);
}
