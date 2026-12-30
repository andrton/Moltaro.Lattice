using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// A session leaves a server process behind on each of two servers, one that waits for the standby and one whose lock it never
// heard of. Until it leads again it knows both, whichever server it asks in between, and ends no process of anybody else.
public sealed class TwoServersProbes
{
    private const string Store = "two_servers";

    private static readonly TimeSpan Question = TimeSpan.FromSeconds(2);

    [PostgreSqlFact]
    public async Task A_session_ends_what_it_left_behind_on_each_of_two_servers_and_nothing_else()
    {
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var toFirst = new NetworkProxy(pair.First.ConnectionString);
        await using var toSecond = new NetworkProxy(pair.Second.ConnectionString);
        var first = new NpgsqlConnectionStringBuilder(toFirst.ConnectionString);
        var second = new NpgsqlConnectionStringBuilder(toSecond.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(pair.First.ConnectionString)
        {
            Host = $"{first.Host}:{first.Port},{second.Host}:{second.Port}",
            HostRecheckSeconds = 1,
            ApplicationName = Store,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            await PairSession.CommitAsync(session, 1, token);
            await pair.UntilShownAsync($"{Store}.receipts", 1);
            await pair.PromoteAsync();
            await using var strangerOnFirst = await StrangerAsync(pair.First, token);
            await using var strangerOnSecond = await StrangerAsync(pair.Second, token);

            // The process on the first server waits for a standby that is none any more, and does not learn that its client left.
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var waiting = PairSession.CommitAsync(session, 2, attempt.Token);
                await pair.UntilWaitingAsync(waiting);
                toFirst.StallLast();
                await attempt.CancelAsync();
                WaitingCall.ExpectInDoubt("commit", await Record.ExceptionAsync(() => waiting));
            }

            var leftOnFirst = await pair.WaitingProcessAsync();

            // The second server gives the lock, and its answer is lost.
            toSecond.HoldRepliesFrom("pg_try_advisory_lock");
            await UntilAsync(session, () => toSecond.HeldReplies == 1, toSecond.StallLast, token);
            var leftOnSecond = await HolderAsync(pair.Second);
            Assert.NotEqual(0, leftOnSecond);

            // The first server is there again, alone: it never confirms, and what the session left there is ended.
            toFirst.Restore();
            await UntilAsync(session, async () => !await IsThereAsync(pair.First, leftOnFirst), token);
            Assert.Equal(leftOnSecond, await HolderAsync(pair.Second));

            // Only the second one is there. The session comes past its own process and leads with what the standby had.
            toFirst.Cut();
            toSecond.Restore();
            Assert.True(await ProviderFailures.ConfirmAsync(session, token).WaitAsync(TestWait.Bound, token));
            Assert.False(await IsThereAsync(pair.Second, leftOnSecond), "The session leads beside the process it left behind.");
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            Assert.Null(await session.FindReceiptAsync(ProviderWrites.Admission(2).OperationId, token));
            await PairSession.CommitAsync(session, 1, 3, token);
            foreach (var stranger in new[] { strangerOnFirst, strangerOnSecond })
            {
                await using var ask = new NpgsqlCommand("SELECT 1", stranger);
                Assert.Equal(1, await ask.ExecuteScalarAsync(token));
            }
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // Asks, without an answer that the session leads, until the condition holds; what is done then comes before the end of the question.
    private static async Task UntilAsync(ILatticePersistenceSession session, Func<bool> condition, Action then, CancellationToken token)
    {
        await Eventually.HoldsAsync(async _ =>
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(Question);
            var asked = session.ConfirmLeadershipAsync(attempt.Token).AsTask();
            while (!asked.IsCompleted && !condition())
            {
                await Task.Delay(1, token);
            }

            var holds = condition();
            if (holds)
            {
                then();
                await attempt.CancelAsync();
            }

            await ExpectNotLeadingAsync(asked);
            return holds;
        }, "The answer of the lock did not come.");
    }

    private static Task UntilAsync(ILatticePersistenceSession session, Func<Task<bool>> condition, CancellationToken token) =>
        Eventually.HoldsAsync(async _ =>
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(Question);
            await ExpectNotLeadingAsync(session.ConfirmLeadershipAsync(attempt.Token).AsTask());
            return await condition();
        }, "The session did not end the process it left behind.");

    private static async Task ExpectNotLeadingAsync(Task<bool> asked)
    {
        var told = await Record.ExceptionAsync(() => asked);
        PairSession.Say($"a question ended with {told?.Message ?? "an answer"}");
        Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome } or OperationCanceledException,
            $"The question ended with {told?.ToString() ?? "an answer"}.");
    }

    private static async Task<NpgsqlConnection> StrangerAsync(PostgreSqlContainer server, CancellationToken token)
    {
        var connection = new NpgsqlConnection(server.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(token));
        return connection;
    }

    private static Task<int> HolderAsync(PostgreSqlContainer server) => server.AskAsync<int>(
        $"SELECT coalesce(({PostgreSqlDatabase.StoreLockBackend.Replace("$1", $"'{Store}'", StringComparison.Ordinal)}), 0)");

    private static Task<bool> IsThereAsync(PostgreSqlContainer server, int process) =>
        server.AskAsync<bool>($"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {process})");
}
