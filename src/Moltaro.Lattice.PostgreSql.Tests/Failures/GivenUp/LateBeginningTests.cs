using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The engine starts a call on a thread of the pool, so a call can begin after it was given up. It finds then that its token has
// fired and leaves the session as it is, whose next call may be in progress (ILatticePersistenceSession).
public sealed class LateBeginningTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private static readonly CancellationToken Fired = new(canceled: true);

    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("lookup")]
    [InlineData("removal")]
    [InlineData("confirmation")]
    public async Task A_call_whose_token_has_fired_before_it_begins_sends_nothing_and_leaves_the_session_its_connection(string call)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var store = $"late_{call}";
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", 1, token);
            var leader = await database.LeadershipBackendAsync(store);
            var passed = (proxy.Connections, proxy.Forwarded);
            Assert.IsAssignableFrom<OperationCanceledException>(await Record.ExceptionAsync(() => BeginAsync(session, call)));
            Assert.Equal(passed, (proxy.Connections, proxy.Forwarded));

            await SessionUse.CommitNextAsync(session, 1, token);
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            Assert.True(await session.ConfirmLeadershipAsync(token));
            Assert.Equal(leader, await database.LeadershipBackendAsync(store));
        }, create: true);
    }

    // While a commit is in doubt, a question leaves alone a process of the session that is busy, since that commit may still
    // arrive there (CommitInDoubtTests). Here none is in doubt: the process waits for a lock on behalf of a lookup that lost its
    // connection, and the question ends it.
    [PostgreSqlFact]
    public async Task A_commit_whose_token_has_fired_before_it_begins_is_not_in_doubt()
    {
        const string Store = "late_doubt";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", 1, token);
            Assert.IsAssignableFrom<OperationCanceledException>(await Record.ExceptionAsync(() => BeginAsync(session, "commit")));

            await gate.HoldAsync($"{Store}.receipts");
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var lookup = session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, attempt.Token).AsTask();
            await gate.UntilHeldAsync(lookup);
            proxy.StallLast();
            await attempt.CancelAsync();
            SessionUse.ExpectCut("lookup", await Eventually.EndsAsync(lookup));

            proxy.Restore();
            await SessionUse.ConfirmBesideAsync(session, "The session took its store for one it has lost.", token);
            await gate.ReleaseAsync();
            await SessionUse.CommitNextAsync(session, 1, token);
        }, create: true);
    }

    private static Task BeginAsync(ILatticePersistenceSession session, string call) => call switch
    {
        "commit" => SessionUse.CommitNextAsync(session, 1, Fired),
        "lookup" => session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, Fired).AsTask(),
        "removal" => session.RemoveReceiptsAsync(ProviderWrites.Admission(1).OperationId.Generation, 1, Fired).AsTask(),
        _ => session.ConfirmLeadershipAsync(Fired).AsTask(),
    };
}
