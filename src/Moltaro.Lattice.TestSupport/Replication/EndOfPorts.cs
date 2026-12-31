using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Replication;

// The end of the counter by which Windows gives out ports: a listener has the last one while this lives, so that the system
// refuses the call that meets it (SystemPort), once a round. For the tests that what asks for a port survives that.
internal sealed class EndOfPorts : IDisposable
{
    private const int First = 49_152;

    private const int Last = 65_534;

    // The ports a round begins with. An attempt that connects several times still ends among them.
    private const int Beginning = 16;

    private const int Rounds = 5;

    // How long a test waits for another socket to give up a port that the system has to remember.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TcpListener _last;

    private EndOfPorts(TcpListener last) => _last = last;

    // Skips the test where the end cannot be held.
    public static EndOfPorts Hold()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a call that meets the end of its ports.");
        return new EndOfPorts(Take(Last));
    }

    public Task PassAsync(Func<Task<int>> attempt) => PassAsync(Last - 1, attempt);

    // The same for an attempt that connects to the listener, which ends the connection: the attempt gives that failure. With
    // remembered, it meets the other refusal of a connect.
    public Task PassAsync(EndingListener listener, Func<Task<Exception>> attempt, bool remembered = false) =>
        remembered ? PassRememberedAsync(listener, attempt) : PassAsync(Last - 1, listener, attempt);

    public void Dispose() => _last.Dispose();

    // A connect that has passed over a port the system remembers with another server goes on over the end, and is refused at
    // the first port, as an address in use, when that is remembered with its own server. The port before the last is held and
    // not remembered: for up to two minutes no bind would get it, and no test would come to the end by the way above.
    private static async Task PassRememberedAsync(EndingListener listener, Func<Task<Exception>> attempt)
    {
        await using (var other = new EndingListener(LoopbackAddresses.Next()))
        {
            await RememberAsync(other, Last - 2);
        }

        await RememberAsync(listener, First);
        using var beforeLast = Take(Last - 1);
        await PassAsync(Last - 3, listener, attempt);
    }

    private static Task PassAsync(int before, EndingListener listener, Func<Task<Exception>> attempt) => PassAsync(before, async () =>
    {
        var failure = await attempt().WaitAsync(TestWait.Bound);
        Assert.False(SystemPort.IsRefused(failure), $"The system refused a port: {failure}");
        var port = listener.TakePort();
        Assert.True(port != 0, $"The attempt did not reach the listener: {failure}");
        return port;
    });

    // Plain binds lead to the port given, then comes the one attempt, which gives the port it got. A port of the
    // beginning shows that the attempt passed the end, and that is enough; otherwise others asked meanwhile, and it is made
    // again. What stays possible: another caller between the two takes the refusal, and the attempt passes without one.
    private static async Task PassAsync(int before, Func<Task<int>> attempt)
    {
        for (var round = 0; round < Rounds; round++)
        {
            if (await OwnThread.Run(() => Lead(before)) && await attempt() is >= First and < First + Beginning)
            {
                return;
            }
        }

        Assert.Skip($"In {Rounds} rounds no attempt was the next after port {before} and got one of the first ports: others asked for ports meanwhile, or the ports of this system end elsewhere.");
    }

    // Whether a bind of one round got the port. Skips the test where the system has another range of ports.
    private static bool Lead(int before)
    {
        for (var asked = First; asked <= Last; asked++)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            SystemPort.Ask(() => socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)));
            var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            Assert.SkipUnless(port is >= First and <= Last, $"This system gives out port {port}: its range is not {First} to {Last}.");
            if (port == before)
            {
                return true;
            }
        }

        return false;
    }

    // Skips the test where another socket has the port.
    private static TcpListener Take(int port)
    {
        var listener = new TcpListener(LoopbackAddresses.Next(), port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException taken)
        {
            listener.Dispose();
            Assert.Skip($"The test cannot have port {port}, one of the last Windows gives out: {taken.Message}");
        }

        return listener;
    }

    // Skips the test where another socket keeps the port.
    private static async Task RememberAsync(EndingListener listener, int port)
    {
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                await listener.RememberAsync(port);
                return;
            }
            catch (SocketException taken)
            {
                Assert.SkipWhen(Stopwatch.GetElapsedTime(began) > Patience, $"The test cannot have port {port}, which the system has to remember: {taken.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }
}
