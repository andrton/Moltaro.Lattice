using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// A connect of a child whose token ends it as it begins is cancelled like any other, although .NET reports an abort
// (docs/design/milestone-1-engine-contract.md, "Waiting"). So an open whose time passes there says what the attempts before
// it met, and never names the end that the child itself gave its connect. An end that comes in later is a cancellation of
// .NET's own, and the tests hold for it too.
public sealed class CancelledConnectTests
{
    private const string OnlyWindows = "The connect is cancelled as it begins by an event that .NET writes on Windows.";

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

    private static readonly HelloBody Hello =
        HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, 1_000, TestOptions.DatabaseName, LeadershipLine.Empty);

    // The token has ended before the name is looked up, so nobody is asked for it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_connect_whose_token_ends_it_as_it_begins_is_cancelled(bool byName)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var port = new ClosedPort();
        using var source = new CancellationTokenSource();
        var connector = ConnectorTo(byName ? new Uri("lattice://orders-master.invalid:7400") : port.Address, new StillTime());

        var end = await EndOfAsync(source, () => connector.ReturnAsync(Hello, source.Token));

        Assert.True(end is OperationCanceledException, $"The connect ended with {end}");
    }

    [Fact]
    public async Task An_open_whose_time_passes_as_its_first_connect_begins_says_that_no_attempt_had_failed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var port = new ClosedPort();
        using var begins = new CancellationTokenSource();
        var time = new ControlledTime();
        await using var passes = begins.Token.Register(() => Pass(time, OpenTimeout));
        var connector = ConnectorTo(port.Address, time);

        var end = await EndOfAsync(begins, () => connector.OpenAsync(Hello, CancellationToken.None));

        var failure = Assert.IsType<LatticeException>(end);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Null(failure.InnerException);
        Assert.Contains("No attempt had failed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_open_whose_time_passes_as_a_later_connect_begins_carries_the_failure_before_it_and_names_that()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var port = new ClosedPort();
        using var begins = new CancellationTokenSource();
        var time = new ControlledTime();
        await using var passes = begins.Token.Register(() => Pass(time, OpenTimeout));
        var connector = ConnectorTo(port.Address, time);
        var pauses = connector.Pauses();
        var opening = connector.OpenAsync(Hello, CancellationToken.None);

        // The end of a pause begins the next connect, on the thread that moves the clock. An open that did not await its
        // pause yet goes on by a thread of the pool instead, and its next pause is taken.
        while (!begins.IsCancellationRequested)
        {
            var pause = pauses.Next();
            await Eventually.HoldsAsync(() => time.HasTimerDueIn(pause), "The attempt before the pause was not refused.");
            await OwnThread.Run(() =>
            {
                using var begin = new CancelledBegin(begins);
                Pass(time, pause);
            });
        }

        var end = await Eventually.EndsAsync(opening);

        var failure = Assert.IsType<LatticeException>(end);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(SocketError.ConnectionRefused, Assert.IsAssignableFrom<SocketException>(failure.InnerException).SocketErrorCode);
        Assert.Contains(nameof(SocketError.ConnectionRefused), failure.Message, StringComparison.Ordinal);
    }

    private static MasterConnector ConnectorTo(Uri master, TimeProvider time) =>
        new(ReplicationNodes.ChildOptions(master, OpenTimeout), new MemoryBudget(), new EngineTestInputs { DeliveryTime = time });

    private static void Pass(ControlledTime time, TimeSpan elapsed)
    {
        time.Advance(elapsed);
        time.DeliverDueTimers();
    }

    // The end of an attempt whose next connect begins on the thread that the step is given, where the source is cancelled at
    // that moment. A thread of its own has no context that would send a continuation of the attempt elsewhere.
    private static async Task<Exception?> EndOfAsync(CancellationTokenSource begins, Func<Task> step)
    {
        Task? attempt = null;

        await OwnThread.Run(() =>
        {
            using var begin = new CancelledBegin(begins);
            attempt = step();
        });
        Assert.True(begins.IsCancellationRequested, "The connect did not begin on this thread, or .NET wrote no event as it began.");

        return await Eventually.EndsAsync(attempt!);
    }
}
