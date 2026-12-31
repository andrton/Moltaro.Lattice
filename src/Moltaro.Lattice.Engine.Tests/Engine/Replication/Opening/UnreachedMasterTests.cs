using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// What the Unavailable of an open says when the child was not accepted within its OpenTimeout
// (docs/design/milestone-1-engine-contract.md, "Reaching the master"): the last attempt that failed, or that none had
// failed. The clock of the child moves only when a test moves it, so the test decides during which step the time passes.
public sealed class UnreachedMasterTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

    // The pause after the first failed attempt, and twice as long after the second.
    private static readonly TimeSpan Pause = new LatticeDatabaseOptions().ShortestReconnectPause;

    [Fact]
    public async Task An_open_whose_master_is_not_there_carries_the_refused_connect_and_names_it()
    {
        using var port = new ClosedPort();
        var time = new ControlledTime();
        var opening = OpenAsync(port.Address, time);

        await time.AdvanceOnceArmedAsync(Pause, OpenTimeout);
        var failure = await UnavailableAsync(opening);

        Assert.StartsWith(NotReached(port.Address), failure.Message, StringComparison.Ordinal);
        Assert.Equal(SocketError.ConnectionRefused, Assert.IsAssignableFrom<SocketException>(failure.InnerException).SocketErrorCode);
        Assert.Contains(nameof(SocketError.ConnectionRefused), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_open_whose_master_ends_the_connection_before_it_answers_carries_that_and_says_it()
    {
        using var front = Listen();
        var address = AddressOf(front);
        var time = new ControlledTime();
        var opening = OpenAsync(address, time);

        using var accepted = await front.AcceptSocketAsync().WaitAsync(Bound);
        accepted.Shutdown(SocketShutdown.Send);
        await time.AdvanceOnceArmedAsync(Pause, OpenTimeout);
        var failure = await UnavailableAsync(opening);

        Assert.StartsWith(NotReached(address), failure.Message, StringComparison.Ordinal);
        Assert.Contains(Assert.IsAssignableFrom<IOException>(failure.InnerException).Message, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_open_with_several_failed_attempts_carries_the_last()
    {
        using var front = Listen();
        var time = new ControlledTime();
        var opening = OpenAsync(AddressOf(front), time);

        // The first attempt reaches a peer that ends the connection, the second one nobody.
        using var accepted = await front.AcceptSocketAsync().WaitAsync(Bound);
        front.Stop();
        accepted.Shutdown(SocketShutdown.Send);
        await time.AdvanceOnceArmedAsync(Pause, Pause);
        await time.AdvanceOnceArmedAsync(2 * Pause, OpenTimeout);
        var failure = await UnavailableAsync(opening);

        Assert.Equal(SocketError.ConnectionRefused, Assert.IsAssignableFrom<SocketException>(failure.InnerException).SocketErrorCode);
        Assert.Contains(nameof(SocketError.ConnectionRefused), failure.Message, StringComparison.Ordinal);
    }

    // The first timer of the clock is the one of the first connect: the time passes as the connect begins.
    [Fact]
    public async Task An_open_whose_time_passes_during_its_first_connect_says_that_no_attempt_had_failed_and_carries_nothing()
    {
        using var port = new ClosedPort();
        ControlledTime? time = null;
        time = new ControlledTime(() =>
        {
            time!.Advance(OpenTimeout);
            time.DeliverDueTimers();
        });

        var failure = await UnavailableAsync(OpenAsync(port.Address, time));

        Assert.StartsWith(NotReached(port.Address), failure.Message, StringComparison.Ordinal);
        Assert.Contains("No attempt had failed", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
    }

    // This master was reached: the text is not the one of a master that was not.
    [Fact]
    public async Task An_open_whose_master_accepts_it_and_says_nothing_until_the_time_is_up_says_that_no_answer_came()
    {
        using var silent = Listen();
        var address = AddressOf(silent);
        var time = new ControlledTime();
        var opening = OpenAsync(address, time);

        // The Hello is sent once the connect and its timer have ended: the next timer is the one of the answer.
        using var accepted = await silent.AcceptSocketAsync().WaitAsync(Bound);
        Assert.NotEqual(0, await accepted.ReceiveAsync(new byte[1]).WaitAsync(Bound));
        await time.AdvanceOnceArmedAsync(OpenTimeout, OpenTimeout);
        var failure = await UnavailableAsync(opening);

        Assert.StartsWith($"The master at {address} did not accept this child within the open timeout of {OpenTimeout}: it replied nothing to the Hello.",
            failure.Message, StringComparison.Ordinal);
        Assert.IsType<TimeoutException>(failure.InnerException);
    }

    private static string NotReached(Uri address) => $"The master at {address} could not be reached within the open timeout of {OpenTimeout}.";

    // The open closes the child when it fails.
    private static Task OpenAsync(Uri address, ControlledTime time) =>
        EngineDatabase.Create(ReplicationNodes.ChildOptions(address, OpenTimeout), new EngineTestInputs { DeliveryTime = time }).OpenAsync().AsTask();

    private static async Task<LatticeException> UnavailableAsync(Task opening)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

        return failure;
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(LoopbackAddresses.Next(), 0);

        SystemPort.Ask(listener.Start);

        return listener;
    }

    private static Uri AddressOf(TcpListener listener) => new($"lattice://{listener.LocalEndpoint}");
}
