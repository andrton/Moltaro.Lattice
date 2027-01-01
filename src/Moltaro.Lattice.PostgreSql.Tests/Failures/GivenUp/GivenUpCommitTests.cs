using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.PostgreSql.Tests.Standbys;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A commit that was given up is still out while the session is asked for its store and goes on. The session knows that the
// store may hold it, uses another connection, and learns nothing from its late return (ILatticePersistenceSession.CommitAsync).
[Collection<EncryptedServerCollection>]
public sealed class GivenUpCommitTests(EncryptedServer encrypted)
{
    // A commit of so many values is one statement, or a large one with error barriers (StoreChange).
    private const int Small = 1;
    private const int Large = 4;

    private const string TakenForLost = "The session took the store that holds its own commit for one it has lost.";

    // The answer is lost, and the driver waits for that to its cancel request, which the proxy holds.
    [PostgreSqlTheory]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public async Task A_commit_that_arrived_although_it_was_given_up_is_found_beside_its_call_and_its_late_return_changes_nothing(int values, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        var store = $"arrived_{values}_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store), async (session, token) =>
        {
            proxy.DropRepliesOfLast();
            using var attempt = new CancellationTokenSource();
            var commit = StoreChange.SendAsync(session, "commit", values, attempt.Token);
            await Eventually.HoldsAsync(async _ => commit.IsCompleted || await server.AskAsync<long>($"SELECT count(*) FROM {store}.receipts") == values,
                "The commit did not arrive.");
            proxy.HoldNext();
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");

            await SessionUse.ConfirmBesideAsync(session, TakenForLost, token);
            for (var value = 1; value <= values; value++)
            {
                Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission((byte)value).OperationId, token));
            }

            await SessionUse.CommitNextAsync(session, values, token);
            Assert.False(commit.IsCompleted, "The commit returned before the driver had its answer.");

            await proxy.ReleaseNextAsync();
            WaitingCall.ExpectInDoubt("commit", await Eventually.EndsAsync(commit));
            await firing;

            // Over the same connection and with the same counters, without another question.
            var process = await SessionUse.LeaderAsync(server, store);
            await SessionUse.CommitNextAsync(session, values + 1, token);
            Assert.True(await session.ConfirmLeadershipAsync(token));
            Assert.Equal(process, await SessionUse.LeaderAsync(server, store));
        }, create: true);
    }

    // The path of the connection goes silent in the middle of the commit. The server notices that its client is gone.
    [PostgreSqlTheory]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public async Task A_commit_given_up_while_it_was_still_being_sent_is_not_found_and_is_sent_again_beside_its_call(int values, bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString, buffer: 64 * 1024);
        var store = $"cut_{values}_{tls}".ToLowerInvariant();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, tls), store), async (session, token) =>
        {
            var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.AtByte(values * Transfer.LargeGroupBytes / 4, () =>
            {
                proxy.SilenceLast();
                silent.SetResult();
            });
            using var attempt = new CancellationTokenSource();
            var commit = Task.Run(() => StoreChange.SendAsync(session, "commit", values, attempt.Token), token);
            await silent.Task.WaitAsync(token);
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => attempt.IsCancellationRequested, "The token did not fire.");
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, store));

            await SessionUse.ConfirmBesideAsync(session, "The session took a store that does not hold its commit for one it has lost.", token);
            Assert.Null(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            await StoreChange.SendAsync(session, "commit", values, token);

            // Over TLS the call is out until now.
            proxy.CutSilent();
            WaitingCall.ExpectInDoubt("commit", await Eventually.EndsAsync(commit));
            await firing;
            await SessionUse.CommitNextAsync(session, values, token);
        }, create: true);
        Assert.Equal(values + 1, await server.AskAsync<long>($"SELECT count(*) FROM {store}.receipts"));
    }

    // The first commit is given up and returns while the outcome of a second one is unknown: what the session noted of the second
    // one stays, or the store that holds it would look like one that is not the session's.
    [PostgreSqlFact]
    public async Task The_late_return_of_a_commit_given_up_does_not_take_back_that_a_later_one_is_in_doubt()
    {
        const string Store = "later_doubt";
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, encrypted: false), Store), async (session, token) =>
        {
            proxy.DropRepliesOfLast();
            using var first = new CancellationTokenSource();
            var commit = StoreChange.SendAsync(session, "commit", Small, first.Token);
            await UntilStoredAsync(1);
            proxy.HoldNext();
            var firing = OwnThread.Run(first.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await SessionUse.ConfirmBesideAsync(session, TakenForLost, token);

            proxy.DropRepliesOfLast();
            using var second = new CancellationTokenSource();
            var later = SessionUse.CommitNextAsync(session, 1, second.Token);
            await UntilStoredAsync(2);
            await proxy.ReleaseNextAsync();
            await Eventually.EndsAsync(commit);
            await firing;
            await second.CancelAsync();
            WaitingCall.ExpectInDoubt("second commit", await Eventually.EndsAsync(later));

            await SessionUse.ConfirmBesideAsync(session, TakenForLost, token);
            await SessionUse.CommitNextAsync(session, 2, token);
        }, create: true);

        Task UntilStoredAsync(long receipts) => Eventually.HoldsAsync(async _ => await server.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts") == receipts,
            $"The store does not hold {receipts} commits.");
    }

    // As above, for a first commit that the store refused, which takes back its own note: the same group sent again has the same
    // counters, so that the two notes differ by nothing else.
    [PostgreSqlFact]
    public async Task The_late_refusal_of_a_commit_given_up_does_not_take_back_that_the_same_group_sent_again_is_in_doubt()
    {
        const string Store = "refused_then_doubt";
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(EncryptedServer.ConnectionString(proxy, encrypted: false), Store), async (session, token) =>
        {
            // The driver has read the refusal and waits for the answers to the rest, which the proxy keeps from the server.
            var refusal = await StoreRefusal.OfAsync(server.ConnectionString, Store, "commit");
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = new CancellationTokenSource();
            proxy.AtByte(Transfer.LargeGroupBytes, proxy.StallLast);
            var refused = refusal.WhenReadAsync(read.SetResult, () => StoreChange.SendAsync(session, "commit", Large, first.Token));
            await read.Task.WaitAsync(token);
            await Eventually.HoldsAsync(() => refused.IsCompleted || proxy.HeldBytes > 0, "Nothing of the commit was left to arrive.");
            proxy.Restore();
            proxy.HoldNext();
            var connections = proxy.Connections;
            var firing = OwnThread.Run(first.Cancel);
            await Eventually.HoldsAsync(() => proxy.Connections > connections, "The driver sent no cancel request.");

            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(server.ConnectionString, Store));
            await SessionUse.ConfirmBesideAsync(session, "The session took a store that does not hold its commit for one it has lost.", token);
            await refusal.LiftAsync();
            proxy.DropRepliesOfLast();
            using var second = new CancellationTokenSource();
            var again = StoreChange.SendAsync(session, "commit", Large, second.Token);
            await Eventually.HoldsAsync(async _ => await server.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts") == Large,
                "The store does not hold the group.");
            Assert.False(refused.IsCompleted, "The refused commit returned before the driver had its answer.");

            await proxy.ReleaseAsync();
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(await Eventually.EndsAsync(refused)).Error);
            await firing;
            await second.CancelAsync();
            WaitingCall.ExpectInDoubt("second commit", await Eventually.EndsAsync(again));

            await SessionUse.ConfirmBesideAsync(session, TakenForLost, token);
            await SessionUse.CommitNextAsync(session, Large, token);
        }, create: true);
    }
}
