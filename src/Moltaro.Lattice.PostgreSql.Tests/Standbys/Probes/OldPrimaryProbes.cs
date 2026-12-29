using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// What an old primary beside the promoted server says does not count, since no standby confirms it (ReturnedPrimaryTests). The
// number of another master that opened the store there does: that master has the store, whatever a standby says. The session
// is told so for good, and is not left in doubt for as long as nothing confirms.
public sealed class OldPrimaryProbes
{
    private const string Store = "old_primary";

    [PostgreSqlFact]
    public async Task A_session_that_meets_another_master_on_an_old_primary_has_lost_its_store_although_no_standby_confirms_it()
    {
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
            ApplicationName = Store,
        };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            await PairSession.CommitAsync(session, 1, token);
            await pair.First.KillAsync();
            await pair.PromoteAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            // The other master opens the store while no standby is required there, and closes it.
            await pair.First.StartAgainAsync();
            await pair.RequireAsync("");
            var other = await new LatticePostgreSqlProvider(pair.First.ConnectionString, Store).OpenAsync(null, AnyCatalog.Accepted, 7, token);
            await other.CloseAsync(token);
            await pair.RequireAsync(StreamingPair.StandbyName);
            var stored = await StoredAsync(pair.First);
            Assert.True(stored.Number > (await StoredAsync(pair.Second)).Number, "The old primary does not hold the number of another master.");

            // A question that waited for the standby would end in doubt.
            proxy.Cut();
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            Assert.False(await ProviderFailures.ConfirmAsync(session, token));
            var lost = await Assert.ThrowsAsync<LatticeException>(() => PairSession.CommitAsync(session, 2, token));
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lost.Error);

            Assert.Equal(stored, await StoredAsync(pair.First));
            await PairSession.UntilGoneAsync(pair, Store);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    private static async Task<(long Number, long Commits)> StoredAsync(PostgreSqlContainer server) =>
        (await server.AskAsync<long>($"SELECT number FROM {Store}.leadership"), await server.AskAsync<long>($"SELECT commits FROM {Store}.control"));
}
