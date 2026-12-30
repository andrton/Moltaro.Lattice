using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Replication;

// The end of the counter by which Windows gives out ports: a socket has the last one while this lives, so that the system
// refuses the call that meets it (SystemPort), once a round. For the tests that what asks for a port survives that.
internal sealed class EndOfPorts : IDisposable
{
    private const int First = 49_152;

    private const int Last = 65_534;

    // The ports a round begins with. An attempt that connects several times still ends among them.
    private const int Beginning = 16;

    private const int Rounds = 5;

    private readonly Socket _last;

    private EndOfPorts(Socket last) => _last = last;

    // Skips the test where the end cannot be held.
    public static EndOfPorts Hold()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a call that meets the end of its ports.");
        var last = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            last.Bind(new IPEndPoint(LoopbackAddresses.Next(), Last));
        }
        catch (SocketException taken)
        {
            last.Dispose();
            Assert.Skip($"The test cannot have port {Last}, the last one Windows gives out: {taken.Message}");
        }

        return new EndOfPorts(last);
    }

    // Plain binds lead to the port before the last, then comes the one attempt, which gives the port it got. A port of the
    // beginning shows that the attempt passed the end, and that is enough; otherwise others asked meanwhile, and it is made
    // again. What stays possible: another caller between the two takes the refusal, and the attempt passes without one.
    public async Task PassAsync(Func<Task<int>> attempt)
    {
        for (var round = 0; round < Rounds; round++)
        {
            if (await OwnThread.Run(Lead) && await attempt() is >= First and < First + Beginning)
            {
                return;
            }
        }

        Assert.Skip($"In {Rounds} rounds no attempt was the next after port {Last - 1} and got one of the first ports: others asked for ports meanwhile, or the ports of this system end elsewhere.");
    }

    // The same for an attempt that connects to the listener, which ends the connection: the attempt gives that failure.
    public Task PassAsync(EndingListener listener, Func<Task<Exception>> attempt) => PassAsync(async () =>
    {
        var failure = await attempt().WaitAsync(TestWait.Bound);
        Assert.False(SystemPort.IsRefused(failure), $"The system refused a port: {failure}");
        var port = listener.TakePort();
        Assert.True(port != 0, $"The attempt did not reach the listener: {failure}");
        return port;
    });

    public void Dispose() => _last.Dispose();

    // Whether a bind of one round got the port before the last. Skips the test where the system has another range of ports.
    private static bool Lead()
    {
        for (var asked = First; asked <= Last; asked++)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            SystemPort.Ask(() => socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)));
            var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            Assert.SkipUnless(port is >= First and <= Last, $"This system gives out port {port}: its range is not {First} to {Last}.");
            if (port == Last - 1)
            {
                return true;
            }
        }

        return false;
    }
}
