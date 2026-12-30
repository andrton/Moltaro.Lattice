using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// What the tests ask of the system goes through SystemPort: the refusal of one port is asked again once, and nothing else.
public sealed class SystemPortTests
{
    private const int Refused = (int)SocketError.NoBufferSpaceAvailable;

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
        var taken = new SocketException((int)SocketError.AddressAlreadyInUse);
        var other = new InvalidOperationException();

        Assert.Equal((1, taken), await AskAsync(taken));
        Assert.Equal((1, other), await AskAsync(other));
    }

    // How often a call was made that fails with each of the failures in turn and then succeeds, and what the caller got: the
    // same from a call that waits and from one that does not.
    private static async Task<(int Calls, Exception? Failure)> AskAsync(params Exception[] failures)
    {
        var calls = 0;
        void Call()
        {
            if (++calls <= failures.Length)
            {
                throw failures[calls - 1];
            }
        }

        var failure = Record.Exception(() => SystemPort.Ask(Call));
        var made = calls;
        calls = 0;
        var awaited = await Record.ExceptionAsync(() => SystemPort.AskAsync(async () =>
        {
            await Task.Yield();
            Call();
        }));
        Assert.Equal((made, failure), (calls, awaited));
        return (made, failure);
    }
}
