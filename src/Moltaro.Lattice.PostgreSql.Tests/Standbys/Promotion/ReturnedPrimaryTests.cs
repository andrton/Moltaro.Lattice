using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// An old primary that is started again beside the promoted server can hold a write that the failover took away, in the place of
// the one the promoted server has: the same counters, other contents. Or it is behind the promoted server. It has no standby
// that confirms anything, so nothing it says counts.
public sealed class ReturnedPrimaryTests
{
    [PostgreSqlFact]
    public async Task A_session_does_not_take_its_store_back_on_an_old_primary_with_equal_counters_and_tells_no_outcome_from_it()
    {
        const string Store = "returned_primary";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();

        // The first server stands first. The second is reached through the proxy, so that the test alone says when it is.
        await using var proxy = new NetworkProxy(pair.Second.ConnectionString);
        var (first, next) = (ProviderWrites.Admission(1).OperationId, ProviderWrites.Admission(2).OperationId);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(FirstThen(pair, proxy), Store), async (session, token) =>
        {
            // Write 1 stands on the first server alone, and no question there settles it.
            await pair.StopReceivingAsync();
            WaitingCall.ExpectInDoubt("commit", await WaitingCall.EndedAsync(pair, EndOfWaitEnum.ByAnAdministrator,
                limit => CommitAsync(session, 0, 1, limit), token));
            await WaitingCall.ExpectNotLeadingAsync(pair, session, [first], token);

            // The failover takes it away. The session lost nothing that it saw confirmed, and goes on with write 2 in its place.
            await pair.First.KillAsync();
            await pair.PromoteAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token), "The session expects a write that was never confirmed.");
            Assert.Null(await session.FindReceiptAsync(first, token));
            await CommitAsync(session, 0, 2, token);

            // Without equal counters the comparison alone would keep the session off the first server.
            await pair.First.StartAgainAsync();
            Assert.Equal(await HeldAsync(pair.Second, Store), await HeldAsync(pair.First, Store));
            proxy.Cut();
            await WaitingCall.ExpectNotLeadingAsync(pair, session, [first, next], token);

            // With the promoted server alone in reach the session goes on where it was.
            await pair.First.KillAsync();
            proxy.Restore();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.Null(await session.FindReceiptAsync(first, token));
            Assert.NotNull(await session.FindReceiptAsync(next, token));
            await CommitAsync(session, 1, 3, token);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // The promoted server lost nothing of the session.
    [PostgreSqlFact]
    public async Task A_session_does_not_give_its_store_up_for_an_old_primary_with_fewer_commits()
    {
        const string Store = "fewer_commits";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.Second.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(FirstThen(pair, proxy), Store), async (session, token) =>
        {
            await CommitAsync(session, 0, 1, token);
            await pair.First.KillAsync();
            await pair.PromoteAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await CommitAsync(session, 1, 2, token);

            await pair.First.StartAgainAsync();
            Assert.Equal(await NumberAsync(pair.Second, Store), await NumberAsync(pair.First, Store));
            Assert.Equal(1, await CommitsAsync(pair.Second, Store) - await CommitsAsync(pair.First, Store));
            await ExpectGoesOnAsync(pair, proxy, session, committed: 2, token);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    [PostgreSqlFact]
    public async Task A_session_does_not_give_its_store_up_for_an_old_primary_that_never_saw_its_open()
    {
        const string Store = "earlier_number";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.Second.ConnectionString);
        var provider = new LatticePostgreSqlProvider(FirstThen(pair, proxy), Store);
        await ProviderWrites.InSessionAsync(provider, (session, token) => CommitAsync(session, 0, 1, token), create: true);
        await pair.First.KillAsync();
        await pair.PromoteAsync();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await pair.First.StartAgainAsync();
            Assert.True(await NumberAsync(pair.First, Store) < await NumberAsync(pair.Second, Store));
            await ExpectGoesOnAsync(pair, proxy, session, committed: 1, token);
        }, bound: 3 * TestWait.Bound);
    }

    // As an instance does that knows the old address alone.
    [PostgreSqlFact]
    public async Task A_session_does_not_give_its_store_up_for_an_old_primary_on_which_another_open_was_refused()
    {
        const string Store = "refused_there";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.Second.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(FirstThen(pair, proxy), Store), async (session, token) =>
        {
            await CommitAsync(session, 0, 1, token);
            await pair.First.KillAsync();
            await pair.PromoteAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await CommitAsync(session, 1, 2, token);

            await pair.First.StartAgainAsync();
            var number = await NumberAsync(pair.First, Store);
            var refused = await WaitingCall.EndedAsync(pair, EndOfWaitEnum.ByAnAdministrator,
                limit => new LatticePostgreSqlProvider(pair.First.ConnectionString, Store).OpenAsync(null, AnyCatalog.Accepted, 7, limit).AsTask(), token);
            Assert.True(refused is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"The open that no standby confirmed was told as {refused?.ToString() ?? "a success"}.");
            Assert.Contains("synchronous standby", refused!.ToString(), StringComparison.Ordinal);
            Assert.Equal(number, await NumberAsync(pair.First, Store));
            await ExpectGoesOnAsync(pair, proxy, session, committed: 2, token);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // The session meets the old primary alone, then the promoted server alone, and goes on there with its next write.
    private static async Task ExpectGoesOnAsync(StreamingPair pair, NetworkProxy proxy, ILatticePersistenceSession session, byte committed,
        CancellationToken token)
    {
        var last = ProviderWrites.Admission(committed).OperationId;
        proxy.Cut();
        await WaitingCall.ExpectNotLeadingAsync(pair, session, [last], token);

        await pair.First.KillAsync();
        proxy.Restore();
        Assert.True(await ProviderFailures.ConfirmAsync(session, token), "The session gave up a store that lost nothing.");
        Assert.NotNull(await session.FindReceiptAsync(last, token));
        await CommitAsync(session, committed, (byte)(committed + 1), token);
    }

    // The first server stands first, and the second is reached through the proxy.
    private static string FirstThen(StreamingPair pair, NetworkProxy proxy)
    {
        var second = new NpgsqlConnectionStringBuilder(proxy.ConnectionString);
        return new NpgsqlConnectionStringBuilder(pair.First.ConnectionString)
        {
            Host = $"{pair.First.Endpoint},{second.Host}:{second.Port}",
            HostRecheckSeconds = 1,
        }.ConnectionString;
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, ulong expected, byte write, CancellationToken token) =>
        Assert.Equal(expected + 1, await session.CommitAsync(expected, (long)expected + 1, new byte[] { 1 },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    private static Task<long> NumberAsync(PostgreSqlContainer server, string store) => server.AskAsync<long>($"SELECT number FROM {store}.leadership");

    private static Task<long> CommitsAsync(PostgreSqlContainer server, string store) => server.AskAsync<long>($"SELECT commits FROM {store}.control");

    // Everything by which a session knows its store.
    private static Task<string> HeldAsync(PostgreSqlContainer server, string store) => server.AskAsync<string>($"""
        SELECT concat_ws(' ', (SELECT number FROM {store}.leadership), sequence, last_root_id, commits, (SELECT generation FROM {store}.base_position))
        FROM {store}.control
        """);
}
