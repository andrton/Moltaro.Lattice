using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// A question whether a session leads that waits for the required standby returns at its token, without the answer of the server
// to the cancel request. It is told as in doubt all the same: the store answers and does not confirm, and nobody else leads.
[Collection<SharedPairCollection>]
public sealed class CutQuestionTests(SharedPair shared)
{
    [PostgreSqlFact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_question_cut_by_its_token_while_the_standby_is_away_is_in_doubt_before_the_server_answers_the_cancel()
    {
        const string Store = "cut_question";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var proxy = new NetworkProxy(standby.Pair.First.ConnectionString);

        // Encrypted, the held connection would wait for the answer to its negotiation and never send the cancel request. The
        // driver waits ten minutes for the answer to that request.
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            Timeout = 600,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            await standby.LeaveAsync();
            Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(standby.Pair.First.ConnectionString, Store));
            using var attempt = new CancellationTokenSource();
            var question = session.ConfirmLeadershipAsync(attempt.Token).AsTask();
            await standby.Pair.UntilWaitingAsync(question);
            proxy.HoldNext();
            var firing = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");

            WaitingCall.ExpectInDoubt("question", await Eventually.EndsAsync(question));

            // Its process still waits and holds the store. The next question ends it.
            await standby.ReturnAsync();
            await SessionUse.ConfirmBesideAsync(session, "The session took its store for one it has lost.", token);
            await proxy.ReleaseNextAsync();
            await firing;
            Assert.True(await session.ConfirmLeadershipAsync(token));
        }, create: true);
    }
}
