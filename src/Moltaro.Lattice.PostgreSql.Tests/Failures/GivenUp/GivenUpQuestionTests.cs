using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The calls to which nothing is lent return at their token and let their connection go behind them. The proxy holds the cancel
// request of the driver meanwhile, so that this takes as long as a test needs.
[Collection<EncryptedServerCollection>]
public sealed class GivenUpQuestionTests(EncryptedServer encrypted)
{
    [PostgreSqlTheory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData("lookup", false)]
    [InlineData("lookup", true)]
    [InlineData("removal", false)]
    [InlineData("removal", true)]
    [InlineData("confirmation", false)]
    [InlineData("confirmation", true)]
    public async Task The_connection_of_a_call_that_returned_at_its_token_goes_with_it_and_the_session_goes_on_over_a_new_one(string call, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"gone_{call}_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", 1, token);
            var process = await SessionUse.LeaderAsync(server, store);
            proxy.HoldReplies();
            using var attempt = new CancellationTokenSource();
            var called = CallAsync(session, call, attempt.Token);
            await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The store did not answer the call.");
            proxy.HoldNext();
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");

            SessionUse.ExpectCut(call, await Eventually.EndsAsync(called));
            await SessionUse.ConfirmBesideAsync(session, "The session took its store for one it has lost.", token);
            await SessionUse.CommitNextAsync(session, 1, token);
            Assert.NotEqual(process, await SessionUse.LeaderAsync(server, store));

            // What the driver does behind the call reaches nobody else.
            proxy.ReleaseReplies();
            await proxy.ReleaseNextAsync();
            await firing;
            await Eventually.HoldsAsync(async _ => !await server.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})"),
                $"The connection of the {call} is still there.");
            await SessionUse.CommitNextAsync(session, 2, token);
            Assert.True(await session.ConfirmLeadershipAsync(token));
        }, create: true);
    }

    // The server has given the lock to the new connection of the question, and the answer comes late, or never.
    [PostgreSqlTheory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_confirmation_given_up_that_gets_the_lock_late_leaves_the_store_to_the_next_question(bool answered)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"late_lock_{answered}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, encrypted: false), store), async (session, token) =>
        {
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, store));
            proxy.HoldRepliesFrom("pg_try_advisory_lock");
            using var attempt = new CancellationTokenSource();
            var question = session.ConfirmLeadershipAsync(attempt.Token).AsTask();
            await Eventually.HoldsAsync(() => question.IsCompleted || proxy.HeldReplies == 1, "The question did not ask for the lock.");
            var late = await SessionUse.LeaderAsync(server, store);
            proxy.HoldNext();
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            SessionUse.ExpectCut("confirmation", await Eventually.EndsAsync(question));

            // The process of the late connection holds the store until it ends, by itself or by the next question.
            if (answered)
            {
                proxy.ReleaseReplies();
            }

            await SessionUse.ConfirmBesideAsync(session, "The session took its store for one it has lost.", token);
            var leader = await SessionUse.LeaderAsync(server, store);
            Assert.NotEqual(late, leader);
            await SessionUse.CommitNextAsync(session, 0, token);

            // The late connection never becomes that of the session.
            proxy.ReleaseReplies();
            await proxy.ReleaseNextAsync();
            await firing;
            await SessionUse.CommitNextAsync(session, 1, token);
            Assert.True(await session.ConfirmLeadershipAsync(token));
            Assert.Equal(leader, await SessionUse.LeaderAsync(server, store));
        }, create: true);
    }

    private static Task CallAsync(ILatticePersistenceSession session, string call, CancellationToken token) => call switch
    {
        "lookup" => session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token).AsTask(),

        // Of a generation that nobody has, so that the receipts stay.
        "removal" => session.RemoveReceiptsAsync(-1, 1, token).AsTask(),
        _ => session.ConfirmLeadershipAsync(token).AsTask(),
    };
}
