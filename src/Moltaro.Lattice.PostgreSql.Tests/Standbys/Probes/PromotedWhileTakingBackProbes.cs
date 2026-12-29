using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// The first server is lost at each step of a session that takes its store back there (PairSession.Steps), and the standby
// is promoted. The session tells the outcome that the promoted server has, whether or not it had received the write
// in doubt, and goes on there.
public sealed class PromotedWhileTakingBackProbes
{
    private const string Store = "promoted_meanwhile";

    public static TheoryData<int, bool> EachStep => new(
        from step in Enumerable.Range(1, PairSession.Steps)
        from received in new[] { false, true }
        select (step, received));

    [PostgreSqlTheory]
    [MemberData(nameof(EachStep))]
    public async Task A_session_whose_server_is_lost_while_it_takes_its_store_back_tells_what_the_promoted_standby_holds(int step, bool received)
    {
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.First.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(pair.ConnectionString(primary: false, proxy))
        {
            ApplicationName = Store,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            await PairSession.CommitAsync(session, 1, token);
            await DoubtAsync(pair, proxy, session, received, token);
            await PairSession.UntilGoneAsync(pair, Store);

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var asked = await PairSession.AskUntilAsync(pair, proxy, session, step, !received && step == PairSession.Steps, attempt.Token);
            await pair.First.KillAsync();
            PairSession.Say("the first server is killed");
            await pair.PromoteAsync();
            PairSession.Say("the pair goes on");
            proxy.ReleaseReplies();

            // The driver can go on to the promoted server while it logs in, and the standby can have confirmed the last step.
            await PairSession.ExpectNoLeadershipAsync(asked, attempt, sent: step == PairSession.Steps,
                unless: step == 1 || (received && step == PairSession.Steps));

            Assert.True(await ProviderFailures.ConfirmAsync(session, token), "The session does not take the promoted store for its own.");
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            Assert.Equal(received, await session.FindReceiptAsync(ProviderWrites.Admission(2).OperationId, token) is not null);
            Assert.Equal(received ? 2 : 1, await pair.Second.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts"));
            await PairSession.CommitAsync(session, received ? 2UL : 1UL, 3, token);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // Write 2 is in doubt: the standby has it and the answer was lost, or the standby had left before.
    private static async Task DoubtAsync(StreamingPair pair, NetworkProxy proxy, ILatticePersistenceSession session, bool received, CancellationToken token)
    {
        if (!received)
        {
            await pair.StopReceivingAsync();
            WaitingCall.ExpectInDoubt("commit",
                await WaitingCall.EndedAsync(pair, EndOfWaitEnum.WithItsSession, limit => PairSession.CommitAsync(session, 2, limit), token));
            return;
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        proxy.HoldReplies();
        var write = PairSession.CommitAsync(session, 2, attempt.Token);
        await Eventually.HoldsAsync(async _ => await pair.First.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts") == 2,
            "The write did not commit on the first server.");
        await attempt.CancelAsync();
        WaitingCall.ExpectInDoubt("commit", await Record.ExceptionAsync(() => write));
        proxy.ReleaseReplies();
    }
}
