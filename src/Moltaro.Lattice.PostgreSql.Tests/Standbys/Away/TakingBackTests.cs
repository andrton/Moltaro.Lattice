using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// A session takes its store back over a new connection only once the standby has confirmed a transaction of that connection, and
// with it everything the session sent before.
[Collection<SharedPairCollection>]
public sealed class TakingBackTests(SharedPair shared)
{
    [PostgreSqlTheory]
    [InlineData("commit", EndOfWaitEnum.ByItsToken)]
    [InlineData("commit", EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("commit", EndOfWaitEnum.WithItsSession)]
    [InlineData("removal", EndOfWaitEnum.ByItsToken)]
    [InlineData("removal", EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("removal", EndOfWaitEnum.WithItsSession)]
    public async Task A_session_whose_change_was_not_confirmed_leads_again_only_once_the_standby_has_that_change(string change, EndOfWaitEnum end)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        var store = $"unconfirmed_{change}_{end}".ToLowerInvariant();
        var operation = ProviderWrites.Admission(1).OperationId;
        var receipts = change == "commit" ? 1L : 0L;
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(standby.Pair.First.ConnectionString, store), async (session, token) =>
        {
            await WaitingCall.PrepareAsync(session, change, token);

            // The store as it is before the change, so that what the standby shows at the end is the change.
            await standby.Pair.UntilShownAsync($"{store}.receipts", 1 - receipts);
            await standby.LeaveAsync();
            WaitingCall.ExpectInDoubt(change,
                await WaitingCall.EndedAsync(standby.Pair, end, limit => StoreChange.SendAsync(session, change, 1, limit), token));

            await WaitingCall.ExpectNotLeadingAsync(standby.Pair, session, [operation], token);

            await standby.ReturnAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            Assert.Equal(receipts == 1, await session.FindReceiptAsync(operation, token) is not null);
            await standby.Pair.UntilShownAsync($"{store}.receipts", receipts);
            Assert.Equal(2UL, await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) },
                ProgressReports.Ignored, token));
        }, create: true);
    }

    // The store holds the counters that the session saw confirmed, which does not prove that it holds the same writes.
    [PostgreSqlFact]
    public async Task A_session_that_sent_nothing_leads_again_only_once_the_standby_is_back()
    {
        const string Store = "nothing_sent";
        await using var standby = await RequiredStandby.OfAsync(shared);
        var connection = standby.Pair.First.ConnectionString;
        var operation = ProviderWrites.Admission(1).OperationId;
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection, Store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", 1, token);
            await standby.LeaveAsync();
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(connection, Store));

            await WaitingCall.ExpectNotLeadingAsync(standby.Pair, session, [operation], token);

            await standby.ReturnAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await session.FindReceiptAsync(operation, token));
        }, create: true);
    }

    // The store holds less than the session saw confirmed. That counts, as what it holds does, once the standby has confirmed it:
    // until then the server could be one that a failover left behind.
    [PostgreSqlTheory]
    [InlineData("less_commits", "control SET commits = commits - 1")]
    [InlineData("less_number", "leadership SET number = number - (1::bigint << 32)")]
    [InlineData("less_base", "base_position SET generation = generation - 1")]
    public async Task A_session_whose_store_lost_something_is_told_so_only_once_the_standby_is_back(string store, string loss)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        var first = standby.Pair.First;
        var provider = new LatticePostgreSqlProvider(first.ConnectionString, store);
        await ProviderWrites.InSessionAsync(provider, (session, token) => StoreChange.SendAsync(session, "commit", 1, token), create: true);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(first.ConnectionString, store));
            await first.ExecuteAsync($"UPDATE {store}.{loss}");
            await standby.LeaveAsync();

            await WaitingCall.ExpectNotLeadingAsync(standby.Pair, session, [ProviderWrites.Admission(1).OperationId], token);

            await standby.ReturnAsync();
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
        });
    }

    // The network keeps the server's side of the connection open, so nothing tells the process that its client is gone. It would
    // hold the store for as long as the standby is away. The same on a server that never saw the open of the session: its number
    // is an earlier one, and the process is still the session's own.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("leadership")]
    [InlineData("earlier_leadership")]
    public async Task A_session_ends_the_process_of_its_own_vanished_connection_that_waits_for_the_standby(string call)
    {
        var store = $"vanished_{call}";
        await using var standby = await RequiredStandby.OfAsync(shared);
        var first = standby.Pair.First;
        await using var proxy = new NetworkProxy(first.ConnectionString);
        var behind = call == "earlier_leadership";
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            if (behind)
            {
                // The first open of a store: what is left is the random half, and the store takes no number below 1.
                await first.ExecuteAsync($"UPDATE {store}.leadership SET number = number - (1::bigint << 32)");
            }

            await standby.LeaveAsync();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task called;
            if (call == "commit")
            {
                called = StoreChange.SendAsync(session, call, 1, attempt.Token);
            }
            else
            {
                Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(first.ConnectionString, store));
                called = session.ConfirmLeadershipAsync(attempt.Token).AsTask();
            }

            await standby.Pair.UntilWaitingAsync(called);
            Assert.False(called.IsCompleted, $"The {call} did not wait for the standby.");
            var process = await standby.Pair.WaitingProcessAsync();

            // Neither the cancel request nor the end of the connection reaches the server.
            proxy.StallLast();
            await attempt.CancelAsync();
            WaitingCall.ExpectInDoubt(call, await Record.ExceptionAsync(() => called));
            proxy.Restore();

            // Each question has a second, as a master gives each an attempt. The one that comes past the old process finds the
            // standby still away.
            Exception? told = null;
            await Eventually.HoldsAsync(async limit =>
            {
                using var question = CancellationTokenSource.CreateLinkedTokenSource(limit);
                question.CancelAfter(TimeSpan.FromSeconds(1));
                told = await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(question.Token).AsTask());
                return told is null or LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome };
            }, "The session did not come past the process of its own connection.");
            WaitingCall.ExpectInDoubt("leadership", told);
            Assert.False(await first.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})"));

            await standby.ReturnAsync();
            Assert.Equal(!behind, await ProviderFailures.ConfirmAsync(session, token));
            if (!behind)
            {
                Assert.Equal(call == "commit", await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token) is not null);
            }
        }, create: true, nonce: 1);
    }
}
