using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The duties of the provider once the token of a call has fired, over a server that takes connections and answers nothing, also
// not the cancel request with which the driver says goodbye, for which it waits ten minutes here (ILatticePersistenceSession).
// They need no PostgreSQL, so they run on every system: TLS is not the same code on Windows and Linux.
public sealed class SilentServerTests
{
    // More than the systems of both sides take while the server does not read.
    private const int LargeBytes = 4 * Transfer.LargeGroupBytes;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // "taking back" is the confirmation over a new connection, whose lock nobody answers.
    [Theory]
    [InlineData("lookup", false)]
    [InlineData("lookup", true)]
    [InlineData("removal", false)]
    [InlineData("removal", true)]
    [InlineData("confirmation", false)]
    [InlineData("confirmation", true)]
    [InlineData("taking back", false)]
    [InlineData("taking back", true)]
    public Task A_call_to_which_nothing_is_lent_returns_when_its_token_fires_and_its_connection_is_used_by_no_other(string call, bool encrypted) => PlayAsync(encrypted, async server =>
    {
        var (session, connection) = await SessionAsync(server);
        if (call == "taking back")
        {
            await connection.DisposeAsync();
            server.FallSilentAt("pg_try_advisory_lock");
        }
        else
        {
            server.FallSilentAt("SELECT");
        }

        using var attempt = new CancellationTokenSource();
        var called = CallAsync(session, call, attempt.Token);
        await server.Silent.WaitAsync(TestWait.Bound, Token);
        Assert.False(called.IsCompleted, "The call ended before its token fired.");

        // On a thread of its own, which a cancel request sent from there would hold.
        var firing = OwnThread.Run(attempt.Cancel);
        SessionUse.ExpectCut(call, await Eventually.EndsAsync(called));

        // It answers at once: no statement goes over the connection of the call given up.
        var lookup = OwnThread.Run(() => session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, Token));
        Assert.Equal(LatticeErrorEnum.LeadershipLost, Assert.IsType<LatticeException>(await Eventually.EndsAsync(lookup)).Error);

        if (!await server.IsAskedToCancelAsync())
        {
            return false;
        }

        // The driver keeps the connection of the call, which may hold the store: the close waits for it as long as its own token
        // allows. It gives its task back once it waits.
        using var release = new CancellationTokenSource();
        var closing = await OwnThread.Run<Task>(() => session.CloseAsync(release.Token).AsTask()).WaitAsync(TestWait.Bound, Token);
        Assert.False(closing.IsCompleted, "The close did not wait for the connection of the call.");
        await release.CancelAsync();
        Assert.IsAssignableFrom<OperationCanceledException>(await Eventually.EndsAsync(closing));
        await server.DisposeAsync();
        await Eventually.EndsAsync(firing);
        return true;
    });

    // The driver sends a command and only then registers on its token, on the thread of the caller. One that has fired by then
    // has it send its cancel request there, and hold the caller until that is answered.
    [Theory]
    [InlineData("lookup", false)]
    [InlineData("lookup", true)]
    [InlineData("removal", false)]
    [InlineData("removal", true)]
    [InlineData("confirmation", false)]
    [InlineData("confirmation", true)]
    [InlineData("taking back", false)]
    [InlineData("taking back", true)]
    [InlineData("read of the journal", false)]
    [InlineData("read of the journal", true)]
    public Task A_call_whose_token_fires_when_the_driver_has_sent_it_and_does_not_wait_for_the_answer_yet_returns_at_once(string call, bool encrypted) => PlayAsync(encrypted, async server =>
    {
        var (session, connection) = await SessionAsync(server);
        var command = 1;
        if (call == "taking back")
        {
            // The first command of the new connection has its answer.
            await connection.DisposeAsync();
            server.FallSilentAt("pg_try_advisory_lock");
            command = 2;
        }
        else
        {
            server.FallSilentAt("SELECT");
        }

        // The server is silent first, so that it does not answer the cancel request either.
        using var attempt = new CancellationTokenSource();
        var silent = false;
        using var firing = new TokenAfterSend(server.Settings, command, attempt, () => silent = server.Silent.Wait(TestWait.Bound));
        var called = OwnThread.Run(() => CallAsync(session, call, attempt.Token));
        await Eventually.HoldsAsync(() => attempt.IsCancellationRequested,
            "The token did not fire: the driver did not send the call on the thread of its caller.");
        SessionUse.ExpectCut(call, await Eventually.EndsAsync(called));
        Assert.True(silent, "The server was not silent when the token fired.");
        return await server.IsAskedToCancelAsync();
    });

    // The thread that sends the cancel request waits until that is answered. The pool is the application's too, and it gives a
    // new thread only after a while, so that its timers and every other call would wait as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task The_cancel_request_of_a_call_given_up_holds_a_thread_that_is_not_one_of_the_pool(bool encrypted) => PlayAsync(encrypted, async server =>
    {
        // Over TLS the driver comes no further than to ask for that.
        const int CancelRequest = 16;
        const int TlsRequest = 8;
        var (session, _) = await SessionAsync(server);
        server.FallSilentAt("SELECT");
        var onThePool = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new DriverMetrics(server.Settings, _ => { }, bytes =>
        {
            if (bytes is CancelRequest or TlsRequest)
            {
                onThePool.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
            }
        });
        using var attempt = new CancellationTokenSource();
        var called = CallAsync(session, "lookup", attempt.Token);
        await server.Silent.WaitAsync(TestWait.Bound, Token);
        await attempt.CancelAsync();
        SessionUse.ExpectCut("lookup", await Eventually.EndsAsync(called));
        if (!await server.IsAskedToCancelAsync())
        {
            return false;
        }

        Assert.False(await onThePool.Task.WaitAsync(TestWait.Bound, Token), "The cancel request holds a thread of the pool.");
        return true;
    });

    // The driver holds whoever ends a connection until its cancel request is answered. Here the token fires as the last of the
    // answer is read, so that the connection says goodbye to its server.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_connection_of_a_call_given_up_is_ended_on_a_thread_that_is_not_one_of_the_pool(bool encrypted)
    {
        const int Goodbye = 5;
        await using var server = new SilentServer(encrypted);
        var (session, _) = await SessionAsync(server);
        using var attempt = new CancellationTokenSource();
        var onThePool = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new DriverMetrics(server.Settings, change =>
        {
            if (change < 0)
            {
                attempt.Cancel();
            }
        }, bytes =>
        {
            if (bytes == Goodbye)
            {
                onThePool.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
            }
        });
        SessionUse.ExpectCut("lookup", await Eventually.EndsAsync(CallAsync(session, "lookup", attempt.Token)));
        Assert.False(await onThePool.Task.WaitAsync(TestWait.Bound, Token), "The end of the connection ran on a thread of the pool.");
    }

    // The driver is still sending the commit. Over TLS it does not return before the system gives the connection up.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_close_of_a_session_does_not_wait_for_a_commit_that_was_given_up(bool encrypted) => PlayAsync(encrypted, async server =>
    {
        var (session, _) = await SessionAsync(server);
        server.FallSilentAt("BEGIN");
        using var attempt = new CancellationTokenSource();
        var decision = new LatticePersistenceDecision(ProviderWrites.Admission(1), new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[LargeBytes]));
        var commit = Task.Run(() => session.CommitAsync(0, 1, new byte[] { 1 }, new[] { decision }, ProgressReports.Ignored, attempt.Token).AsTask(), Token);
        await server.Silent.WaitAsync(TestWait.Bound, Token);
        var firing = OwnThread.Run(attempt.Cancel);
        await Eventually.HoldsAsync(() => attempt.IsCancellationRequested, "The token did not fire.");
        if (!await server.IsAskedToCancelAsync())
        {
            return false;
        }

        // On a thread of its own: the driver holds whoever ends its connection until the cancel request has its answer.
        var closing = OwnThread.Run(() => session.CloseAsync(Token));
        Assert.Null(await Eventually.EndsAsync(closing));
        Assert.False(commit.IsCompletedSuccessfully);
        await server.DisposeAsync();
        await Eventually.EndsAsync(firing);

        // It may have reached the server for all that the session knows.
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(commit)).Error);
        return true;
    });

    // Once more when the run says that no cancel request reached its server. Windows refuses one connect in a round of its ports
    // (SystemPort), the driver does not ask again for that of a cancel request, and ends the connection of the call at once. No
    // other system does, so there the provider lost the request or ended the connection too early.
    private static async Task PlayAsync(bool encrypted, Func<SilentServer, Task<bool>> run)
    {
        await using (var server = new SilentServer(encrypted))
        {
            if (await run(server))
            {
                return;
            }
        }

        Assert.True(OperatingSystem.IsWindows(), "No cancel request reached the server.");
        TestContext.Current.TestOutputHelper?.WriteLine("No cancel request reached the server: the call is made once more.");
        await using var another = new SilentServer(encrypted);
        Assert.True(await run(another), "No cancel request reached the server, also not when the call was made once more.");
    }

    // A session that leads, as an open would give it.
    private static async Task<(ILatticePersistenceSession Session, StoreConnection Connection)> SessionAsync(SilentServer server)
    {
        var connection = await StoreConnection.ConnectAsync(server.ConnectionString, "", Token);
        var head = new LatticePersistenceHead(0, 0, default, default);
        return (new PostgreSqlSession(connection, server.ConnectionString, "store", [1], 1, head, 1, 0, [0]), connection);
    }

    private static Task CallAsync(ILatticePersistenceSession session, string call, CancellationToken token) => call switch
    {
        "lookup" => session.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token).AsTask(),
        "removal" => session.RemoveReceiptsAsync(1, 1, token).AsTask(),
        "read of the journal" => session.ReadJournalAsync(0, 1, token).GetAsyncEnumerator(CancellationToken.None).MoveNextAsync().AsTask(),
        _ => session.ConfirmLeadershipAsync(token).AsTask(),
    };
}
