using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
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

    // How long a test makes rounds, and waits for another socket to give up a port. Where these tests run alone it is longer
    // than the two minutes for which no bind to port 0 gets a port the system remembers: what ran before leaves such ports.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(Environment.GetEnvironmentVariable("LATTICE_PORTS_ALONE") == "1" ? 150 : 10);

    private readonly TcpListener _last;

    private EndOfPorts(TcpListener last) => _last = last;

    // Skips the test where the end cannot be held.
    public static async Task<EndOfPorts> HoldAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a call that meets the end of its ports.");
        return new EndOfPorts(await TakeAsync(Last));
    }

    public Task PassAsync(Func<Task<int>> attempt) => PassAsync(Last - 1, attempt);

    // The same for an attempt that connects to the listener, which ends the connection: the attempt gives that failure. With
    // remembered, it meets the other refusal of a connect.
    public Task PassAsync(EndingListener listener, Func<Task<Exception>> attempt, bool remembered = false) =>
        remembered ? PassRememberedAsync(listener, attempt) : PassAsync(Last - 1, () => ReachAsync(listener, attempt));

    public void Dispose() => _last.Dispose();

    // A connect that has passed over a port the system remembers with another server goes on over the end, and is refused at
    // the first port, as an address in use, when that is remembered with its own server. The port before the last is held and
    // not remembered: for up to two minutes no bind would get it, and no test would come to the end by the way above.
    private static async Task PassRememberedAsync(EndingListener listener, Func<Task<Exception>> attempt)
    {
        await using var other = new EndingListener(LoopbackAddresses.Next());
        using var beforeLast = await TakeAsync(Last - 1);
        await PassAsync(Last - 3, () => ReachAsync(listener, attempt), async () =>
        {
            await RememberAsync(other, Last - 2);
            await RememberAsync(listener, First);
        });
    }

    private static async Task<int> ReachAsync(EndingListener listener, Func<Task<Exception>> attempt)
    {
        var failure = await attempt().WaitAsync(TestWait.Bound);
        Assert.False(SystemPort.IsRefused(failure), $"The system refused a port: {failure}");
        var port = listener.TakePort();
        Assert.True(port != 0, $"The attempt did not reach the listener: {failure}");
        return port;
    }

    // Plain binds lead to the port given, then comes the one attempt, which gives the port it got. A port of the
    // beginning shows that the attempt passed the end, and that is enough; otherwise others asked meanwhile, and it is made
    // again. What stays possible: another caller between the two takes the refusal, or the system forgets a connection there,
    // and the attempt passes without one.
    private static async Task PassAsync(int before, Func<Task<int>> attempt, Func<Task>? remember = null)
    {
        // An attempt that got a first port that was remembered met no refusal: the system had forgotten it meanwhile.
        var least = remember is null ? First : First + 1;
        var began = Stopwatch.GetTimestamp();
        var rounds = 0;
        do
        {
            rounds++;
            if (remember is not null)
            {
                await remember();
            }

            if (await OwnThread.Run(() => Lead(before)) && await attempt() is var port && port >= least && port < First + Beginning)
            {
                return;
            }
        }
        while (Stopwatch.GetElapsedTime(began) < Patience);

        Assert.Skip($"In {rounds} rounds no attempt was the next after port {before} and got one of the first ports: others asked for ports meanwhile or have one of these, or the ports of this system end elsewhere. {Holders()}");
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

    private static async Task<TcpListener> TakeAsync(int port)
    {
        var listener = new TcpListener(LoopbackAddresses.Next(), port) { ExclusiveAddressUse = true };
        try
        {
            await WaitForPortAsync(port, () =>
            {
                listener.Start();
                return Task.CompletedTask;
            });
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private static Task RememberAsync(EndingListener listener, int port) => WaitForPortAsync(port, () => listener.RememberAsync(port));

    // Skips the test where another socket keeps the port.
    private static async Task WaitForPortAsync(int port, Func<Task> use)
    {
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                await use();
                return;
            }
            catch (SocketException taken)
            {
                if (Stopwatch.GetElapsedTime(began) > Patience)
                {
                    Assert.Skip($"The test cannot have port {port}: {taken.Message} {Holders()}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    // The addresses that have a port of the end or the beginning on this machine, or had it and are remembered, this test
    // included. Not shown: the process, a port that is bound and nothing more, and one the system keeps back.
    private static string Holders()
    {
        var tcp = IPGlobalProperties.GetIPGlobalProperties();
        var connections = tcp.GetActiveTcpConnections().Where(connection => IsOfARound(connection.LocalEndPoint)).Select(connection => $"{connection.LocalEndPoint} to {connection.RemoteEndPoint} {connection.State}");
        var listeners = tcp.GetActiveTcpListeners().Where(IsOfARound).Select(listener => $"{listener} listens");
        return $"At these ports: {string.Join(", ", listeners.Concat(connections))}.";
    }

    private static bool IsOfARound(IPEndPoint end) => end.Port is (>= First and < First + Beginning) or (>= Last - 3 and <= Last);
}
