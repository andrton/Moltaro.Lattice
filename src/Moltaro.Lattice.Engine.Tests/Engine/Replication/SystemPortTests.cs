using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// What the tests ask of the system goes through SystemPort: the refusal of one port is asked again once, and nothing else.
public sealed class SystemPortTests
{
    private const int Refused = (int)SocketError.NoBufferSpaceAvailable;

    private const int InUse = (int)SocketError.AddressAlreadyInUse;

    [Fact]
    public async Task One_refusal_is_asked_again_also_when_a_driver_holds_it_in_a_failure_of_its_own()
    {
        Assert.Equal((2, null), await AskAsync(new SocketException(Refused)));
        Assert.Equal((2, null), await AskAsync(new IOException("The driver could not connect.", new SocketException(Refused))));
        Assert.Equal((2, null), await AskAsync(new IOException("The driver could not connect to any host.",
            new AggregateException(new TimeoutException(), new IOException("One host.", new SocketException(Refused))))));
    }

    [Fact]
    public async Task A_second_refusal_reaches_the_caller()
    {
        var second = new SocketException(Refused);

        Assert.Equal((2, second), await AskAsync(new SocketException(Refused), second));
    }

    [Fact]
    public async Task Another_error_is_not_asked_again()
    {
        var other = new InvalidOperationException();

        Assert.Equal((1, other), await AskAsync(other));
    }

    // To a bind it says that the port is taken. A connect got a port that the system remembers with the same server.
    [Fact]
    public async Task An_address_in_use_is_asked_again_once_for_a_connect_and_not_for_a_bind()
    {
        var first = new SocketException(InUse);
        var second = new SocketException(InUse);

        Assert.Equal((1, first), AskToBind(first));
        Assert.Equal((2, null), await AskToConnectAsync(first));
        Assert.Equal((2, null), await AskToConnectAsync(new IOException("The driver could not connect.", first)));
        Assert.Equal((2, second), await AskToConnectAsync(first, second));
    }

    // The same from a bind and from a connect.
    private static async Task<(int Calls, Exception? Failure)> AskAsync(params Exception[] failures)
    {
        var bound = AskToBind(failures);
        Assert.Equal(bound, await AskToConnectAsync(failures));
        return bound;
    }

    // How often a call was made that fails with each of the failures in turn and then succeeds, and what the caller got.
    private static (int Calls, Exception? Failure) AskToBind(params Exception[] failures)
    {
        var calls = 0;
        var failure = Record.Exception(() => SystemPort.Ask(() => Fail(failures, ref calls)));
        return (calls, failure);
    }

    private static async Task<(int Calls, Exception? Failure)> AskToConnectAsync(params Exception[] failures)
    {
        var calls = 0;
        var failure = await Record.ExceptionAsync(() => SystemPort.AskAsync(async () =>
        {
            await Task.Yield();
            Fail(failures, ref calls);
        }));
        return (calls, failure);
    }

    private static void Fail(Exception[] failures, ref int calls)
    {
        if (++calls <= failures.Length)
        {
            throw failures[calls - 1];
        }
    }
}
