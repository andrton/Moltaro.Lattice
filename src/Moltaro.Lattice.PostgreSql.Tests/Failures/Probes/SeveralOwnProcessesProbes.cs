using System.Diagnostics;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A commit is in doubt for long: the standby is away, and the path to the server drops and returns, each time at another moment
// of a question. So several server processes of the session are there at once: one that still receives the commit, one that has
// the store and waits for the standby, one that was refused the store and could not say so. The proxy keeps the server's side of
// each open, so none of them ends by itself. Each is judged by what it does itself.
public sealed class SeveralOwnProcessesProbes
{
    private const string Store = "several_own";
    private const int Rounds = 3;
    private const string Own = $"SELECT FROM pg_stat_activity WHERE application_name = '{Store}'";

    [PostgreSqlFact]
    public async Task A_session_in_doubt_comes_past_every_process_it_left_behind_and_leaves_alone_only_the_one_that_receives_its_commit()
    {
        await using var server = await PostgreSqlContainer.StartAsync();
        var direct = new NpgsqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = Store };
        await using var proxy = new NetworkProxy(direct.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, Store), async (session, token) =>
        {
            await server.RequireStandbyAsync("nobody");
            await LeaveReceivingAsync(session, proxy, token);
            var receiving = await HolderAsync(server);
            await LeaveUnheardAsync(session, proxy, token);
            for (var question = 0; question < 3; question++)
            {
                await ExpectHeldAsync(session, server, token);
                Assert.Equal(receiving, await HolderAsync(server));
            }

            await UntilAsync(server, $"NOT EXISTS ({Own} AND pid <> {receiving})", "The process that was refused the store is still there", token);
            await proxy.ReleaseAsync();
            await UntilAsync(server, $"EXISTS ({Own} AND pid = {receiving} AND wait_event = 'SyncRep')", "The commit does not wait for the standby", token);

            for (var round = 0; round < Rounds; round++)
            {
                await ExpectHeldAsync(session, server, token);
                await UntilAsync(server, $"NOT EXISTS ({Own})", $"In round {round} one question did not end all that was left behind", token);
                await LeaveWaitingAsync(session, proxy, server, token);
                await LeaveUnheardAsync(session, proxy, token);
                Assert.Equal(2, await server.AskAsync<long>($"SELECT count(*) FROM ({Own})"));
            }

            await server.RequireStandbyAsync("");
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            Assert.NotNull(await session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token));
            Assert.Equal(2UL, await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) },
                ProgressReports.Ignored, token));
            await UntilAsync(server, $"(SELECT count(*) FROM ({Own})) = 1", "The session leads beside a process it left behind", token);
        }, create: true, bound: 3 * TestWait.Bound);
    }

    // The path drops in the middle of the statement that carries the commit.
    private static Task LeaveReceivingAsync(ILatticePersistenceSession session, NetworkProxy proxy, CancellationToken token)
    {
        proxy.AtByte(Transfer.LargeGroupBytes / 4, proxy.StallLast);
        return LeaveAsync(proxy, limit => StoreChange.SendAsync(session, "commit", 1, limit), () => Task.FromResult(proxy.HoldsCommit), inDoubt: true, token);
    }

    // The path drops while the question waits for the standby, with the lock of the store.
    private static Task LeaveWaitingAsync(ILatticePersistenceSession session, NetworkProxy proxy, PostgreSqlContainer server, CancellationToken token) =>
        LeaveAsync(proxy, limit => session.ConfirmLeadershipAsync(limit).AsTask(),
            () => server.AskAsync<bool>($"SELECT EXISTS ({Own} AND wait_event = 'SyncRep')"), inDoubt: true, token);

    // The path drops with the answer that another process holds the store. The answer names its column after the function.
    private static Task LeaveUnheardAsync(ILatticePersistenceSession session, NetworkProxy proxy, CancellationToken token)
    {
        var held = proxy.HeldReplies;
        proxy.HoldRepliesFrom("pg_try_advisory_lock");
        return LeaveAsync(proxy, limit => session.ConfirmLeadershipAsync(limit).AsTask(), () => Task.FromResult(proxy.HeldReplies > held), inDoubt: false, token);
    }

    // Drops the path of the call once it is there, ends the call and lets new connections pass again.
    private static async Task LeaveAsync(NetworkProxy proxy, Func<CancellationToken, Task> call, Func<Task<bool>> there, bool inDoubt, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var called = call(attempt.Token);
        await Eventually.HoldsAsync(async _ => called.IsCompleted || await there(), "The call did not come to the point where its path drops.");
        proxy.StallLast();
        await attempt.CancelAsync();
        var told = await Record.ExceptionAsync(() => called);
        var expected = inDoubt ? told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome } : told is OperationCanceledException;
        Assert.True(expected, $"The call whose path dropped was told {told?.ToString() ?? "a success"}.");
        proxy.Restore();
    }

    private static async Task ExpectHeldAsync(ILatticePersistenceSession session, PostgreSqlContainer server, CancellationToken token)
    {
        var told = await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(token).AsTask());
        Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable },
            $"Beside its own process the session was told {told?.ToString() ?? "an answer"}. On the server: {await SeenAsync(server)}.");
    }

    private static async Task UntilAsync(PostgreSqlContainer server, string condition, string failure, CancellationToken token)
    {
        var waited = Stopwatch.StartNew();
        while (!await server.AskAsync<bool>($"SELECT {condition}"))
        {
            Assert.True(waited.Elapsed < TestWait.Bound, $"{failure}. On the server: {await SeenAsync(server)}.");
            await Task.Delay(10, token);
        }
    }

    private static Task<int> HolderAsync(PostgreSqlContainer server) => server.AskAsync<int>(
        $"SELECT coalesce(({PostgreSqlDatabase.StoreLockBackend.Replace("$1", $"'{Store}'", StringComparison.Ordinal)}), 0)");

    // The processes of the session, the oldest first.
    private static Task<string> SeenAsync(PostgreSqlContainer server) => server.AskAsync<string>($"""
        SELECT coalesce(string_agg(concat_ws(' ', pid, state, wait_event), ', ' ORDER BY backend_start), 'none')
        FROM pg_stat_activity WHERE application_name = '{Store}'
        """);
}
