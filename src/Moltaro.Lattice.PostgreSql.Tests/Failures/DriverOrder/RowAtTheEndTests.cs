using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.DriverOrder;

// The connection of a large change ends while the change is still being sent and its first statements have been answered
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"): the call ends all the same.
[Collection<DriverLogCollection>]
public sealed class RowAtTheEndTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Large, and far more than the sockets hold with this buffer.
    private const int Values = 4;
    private const int Buffer = 64 * 1024;

    // The check of the leadership and the statement after it, before the payload.
    private const int Answers = 2;

    private const int ConnectSeconds = 3;

    // An attempt and twice the connect timeout, as the contract bounds a call, and 10 s for a busy machine.
    private static readonly TimeSpan EndOfCall = Blobs.DefaultAttempt + (2 * TimeSpan.FromSeconds(ConnectSeconds)) + TimeSpan.FromSeconds(10);

    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    public async Task A_large_change_whose_connection_ends_just_before_an_answer_is_read_ends(string change)
    {
        var token = TestContext.Current.CancellationToken;
        await using var proxy = new NetworkProxy(database.ConnectionString, Buffer);
        var isCut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var order = new RowAtTheEnd(() =>
        {
            proxy.Cut();
            isCut.SetResult();
        });
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
        var session = await new LatticePostgreSqlProvider(connection, $"row_at_end_{change}").OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);
        if (change == "save")
        {
            // The first save opens the connection of the base.
            await StoreChange.SendAsync(session, change, 1, token);
        }

        // The server gets the first statements and not the payload, so the change is still being sent at the cut.
        proxy.JoinAnswers(Answers, RowAtTheEnd.Notice);
        proxy.AtByte(Transfer.Margin, () => isCut.Task.Wait(EndOfCall));
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(Blobs.DefaultAttempt);
        var call = Task.Run(() => StoreChange.SendAsync(session, change, Values, attempt.Token), token);

        // One that does not end blocks its threads for good, and the close of its session would wait for it.
        Assert.True(await Task.WhenAny(call, Task.Delay(EndOfCall, token)) == call,
            $"The {change} did not end within {EndOfCall}: Npgsql waits for the send that it is itself in. The order was met: {order.Met}.");
        Assert.True(order.Met, "An answer was not read between the end of the connection and the cleanup of its reader.");
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => call)).Error);

        // The close cannot reach the store that it releases.
        await Record.ExceptionAsync(() => session.CloseAsync(token).AsTask().WaitAsync(TestWait.Bound, token));
    }
}
