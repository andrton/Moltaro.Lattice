using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// An old primary that is started again beside the promoted server can hold a write that the failover took away, in the place of
// the one the promoted server has: the same counters, other contents. It has no standby that confirms anything.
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
        var second = new NpgsqlConnectionStringBuilder(proxy.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(pair.First.ConnectionString)
        {
            Host = $"{pair.First.Endpoint},{second.Host}:{second.Port}",
            HostRecheckSeconds = 1,
        };
        var (first, next) = (ProviderWrites.Admission(1).OperationId, ProviderWrites.Admission(2).OperationId);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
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

    private static async Task CommitAsync(ILatticePersistenceSession session, ulong expected, byte write, CancellationToken token) =>
        Assert.Equal(expected + 1, await session.CommitAsync(expected, (long)expected + 1, new byte[] { 1 },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    // Everything by which a session knows its store.
    private static Task<string> HeldAsync(PostgreSqlContainer server, string store) => server.AskAsync<string>($"""
        SELECT concat_ws(' ', (SELECT number FROM {store}.leadership), sequence, last_root_id, commits, (SELECT generation FROM {store}.base_position))
        FROM {store}.control
        """);
}
