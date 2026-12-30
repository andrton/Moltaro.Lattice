using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Replication;

// The end of the counter by which Windows gives out ports: a socket has the last one while this lives, so that the system
// refuses the call that meets it (SystemPort), once a round. For the tests that what asks for a port survives that.
internal sealed class EndOfPorts : IDisposable
{
    // The calls of one round, from port 49152 to the last.
    public const int Round = 16_383;

    private const int Last = 65_534;

    // From here a test goes on by the calls it is about: few, and still so many that other tests seldom pass them all.
    private const int Near = Last - 64;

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

    // Twice: plain binds lead near the end, then attempts, each one connect to the listener, lead past it, as their
    // ports show. Other tests ask for ports at the same time, and one of them may take the refusal of a round.
    public async Task PassAsync(EndingListener listener, Func<Task<Exception>> attempt)
    {
        for (var round = 0; round < 2; round++)
        {
            await OwnThread.Run(Approach);
            int port;
            do
            {
                var failure = await attempt().WaitAsync(TestWait.Bound);
                Assert.False(SystemPort.IsRefused(failure), $"The system refused a port: {failure}");
                port = listener.TakePort();
                Assert.True(port != 0, $"The attempt did not reach the listener: {failure}");
            }
            while (port >= Near);
        }
    }

    public void Dispose() => _last.Dispose();

    private static void Approach()
    {
        for (var asked = 0; asked < 2 * Round; asked++)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            SystemPort.Ask(() => socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)));
            if (((IPEndPoint)socket.LocalEndPoint!).Port >= Near)
            {
                return;
            }
        }

        Assert.Fail($"{2 * Round} binds did not come near port {Last}.");
    }
}
