using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// The first server holds a change that its standby did not confirm. The session does not lead on what a failover could take
// away: it leads again once the standby has everything the session sent.
[Collection<SharedPairCollection>]
public sealed class LeadershipInDoubtTests(SharedPair shared)
{
    // Three times, so that no question changes what the next one is answered.
    private const int Questions = 3;

    [PostgreSqlTheory]
    [InlineData("commit", EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("commit", EndOfWaitEnum.WithItsSession)]
    [InlineData("removal", EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("removal", EndOfWaitEnum.WithItsSession)]
    public async Task A_session_in_doubt_leads_again_only_once_the_standby_has_what_it_sent(string change, EndOfWaitEnum end)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        var store = $"doubt_{change}_{end}".ToLowerInvariant();
        var operation = ProviderWrites.Admission(1).OperationId;
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(standby.Pair.First.ConnectionString, store), async (session, token) =>
        {
            await WaitingCall.PrepareAsync(session, change, token);
            await standby.LeaveAsync();
            WaitingCall.ExpectInDoubt(change,
                await WaitingCall.EndedAsync(standby.Pair, end, limit => StoreChange.SendAsync(session, change, 1, limit), token));

            for (var question = 0; question < Questions; question++)
            {
                WaitingCall.ExpectInDoubt("leadership", await AskedAsync(standby.Pair, session, token));

                // The receipts of the first server alone are not told as the store's word.
                var lookup = await Assert.ThrowsAsync<LatticeException>(() => session.FindReceiptAsync(operation, token).AsTask());
                Assert.Equal(LatticeErrorEnum.LeadershipLost, lookup.Error);
            }

            await standby.ReturnAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            var receipts = change == "commit" ? 1L : 0L;
            Assert.Equal(receipts == 1, await session.FindReceiptAsync(operation, token) is not null);
            await Eventually.HoldsAsync(async _ => await standby.Pair.Second.AskAsync<long>($"SELECT count(*) FROM {store}.receipts") == receipts,
                $"The standby does not hold the {change}.");
            Assert.Equal(2UL, await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) },
                ProgressReports.Ignored, token));
        }, create: true);
    }

    // The network keeps the server's side of the connection open, so nothing tells the process of the commit that its client is
    // gone. It would hold the store for as long as the standby is away.
    [PostgreSqlFact]
    public async Task A_session_ends_the_process_of_its_own_vanished_connection_that_waits_for_the_standby()
    {
        const string Store = "vanished_client";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var proxy = new NetworkProxy(standby.Pair.First.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await standby.LeaveAsync();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var commit = StoreChange.SendAsync(session, "commit", 1, attempt.Token);
            await standby.Pair.UntilWaitingAsync(commit);
            var process = await standby.Pair.WaitingProcessAsync();

            // Neither the cancel request nor the end of the connection reaches the server.
            proxy.StallLast();
            await attempt.CancelAsync();
            WaitingCall.ExpectInDoubt("commit", await Record.ExceptionAsync(() => commit));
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
            Assert.False(await standby.Pair.First.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})"));

            await standby.ReturnAsync();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
        }, create: true);
    }

    // What the session answers to the question whether it leads while its question waits for the standby. It asks again while
    // the process of an earlier connection still ends, and when the token fired before the question reached the server.
    private static async Task<Exception?> AskedAsync(StreamingPair pair, ILatticePersistenceSession session, CancellationToken cancellationToken)
    {
        while (true)
        {
            var told = await WaitingCall.EndedAsync(pair, EndOfWaitEnum.ByItsToken, token => session.ConfirmLeadershipAsync(token).AsTask(), cancellationToken);
            if (told is not (LatticeException { Error: LatticeErrorEnum.Unavailable } or OperationCanceledException))
            {
                return told;
            }

            await Task.Delay(10, cancellationToken);
        }
    }
}
