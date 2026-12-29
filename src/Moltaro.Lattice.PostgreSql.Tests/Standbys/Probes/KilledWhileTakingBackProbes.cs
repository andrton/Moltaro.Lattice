using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// The first server ends at each step of a session that takes its store back (PairSession.Steps), and starts again with the
// standby there or away. The session never leads on what was not confirmed, and goes on with every write once the pair is whole.
[Collection<SharedPairCollection>]
public sealed class KilledWhileTakingBackProbes(SharedPair shared)
{
    public static TheoryData<int, bool> EachStep => new(
        from step in Enumerable.Range(1, PairSession.Steps)
        from away in new[] { false, true }
        select (step, away));

    [PostgreSqlTheory]
    [MemberData(nameof(EachStep))]
    public async Task A_session_whose_server_ends_while_it_takes_its_store_back_leads_again_with_every_write(int step, bool away)
    {
        var store = $"killed_{step}_{(away ? "away" : "there")}";
        await using var standby = await RequiredStandby.OfAsync(shared);
        var pair = standby.Pair;
        await using var proxy = new NetworkProxy(pair.First.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            ApplicationName = store,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        LatticeOperationId[] writes = [ProviderWrites.Admission(1).OperationId, ProviderWrites.Admission(2).OperationId];
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, store), async (session, token) =>
        {
            await PairSession.CommitAsync(session, 1, token);
            await standby.LeaveAsync();
            WaitingCall.ExpectInDoubt("commit",
                await WaitingCall.EndedAsync(pair, EndOfWaitEnum.WithItsSession, limit => PairSession.CommitAsync(session, 2, limit), token));
            if (!away)
            {
                await standby.ReturnAsync();
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var asked = await PairSession.AskUntilAsync(pair, proxy, session, step, away && step == PairSession.Steps, attempt.Token);
            await pair.First.KillAsync();
            PairSession.Say("the first server is killed");
            await pair.First.StartAgainAsync();
            PairSession.Say("the pair goes on");
            proxy.ReleaseReplies();
            await PairSession.ExpectNoLeadershipAsync(asked, attempt, sent: step == PairSession.Steps, unless: !away && step == PairSession.Steps);

            if (away)
            {
                await WaitingCall.ExpectNotLeadingAsync(pair, session, writes, token);
                await standby.ReturnAsync();
            }

            await pair.UntilSynchronousAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            foreach (var write in writes)
            {
                Assert.NotNull(await session.FindReceiptAsync(write, token));
            }

            await PairSession.CommitAsync(session, 3, token);
            await Eventually.HoldsAsync(async _ => await pair.Second.AskAsync<long>($"SELECT count(*) FROM {store}.receipts") == 3,
                "The standby does not hold every write.");
            await Eventually.HoldsAsync(
                async _ => await pair.First.AskAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{store}'") == 1,
                "The session left a server process behind.");
        }, create: true, bound: 3 * TestWait.Bound);
    }
}
