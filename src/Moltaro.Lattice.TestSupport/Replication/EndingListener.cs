using System.Net;
using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.TestSupport.Replication;

// A listener of a test that ends every connection at once and notes the port the other side had, for the tests of what the
// system gives to a connect (EndOfPorts). ListeningPort is the form that ends one attempt when the test says so.
internal sealed class EndingListener : IAsyncDisposable
{
    private readonly TcpListener _listener;

    private readonly CancellationTokenSource _closing = new();

    private readonly Task _accepting;

    private int _port;

    private volatile bool _remembering;

    public EndingListener(IPAddress address)
    {
        _listener = new TcpListener(address, 0);
        SystemPort.Ask(_listener.Start);
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _accepting = AcceptAsync();
    }

    public IPEndPoint EndPoint { get; }

    // The port of the last connection, given once: 0 when none came since. Who has seen the end of its connection finds it.
    public int TakePort() => Interlocked.Exchange(ref _port, 0);

    // Connects from the port and ends that connection in order, before this side does: the system remembers the two addresses
    // for up to two minutes then, and refuses the connect while it does. SocketException when another socket has the port.
    // Called while nobody else connects.
    public async Task RememberAsync(int port)
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, port));
        _remembering = true;
        try
        {
            await client.ConnectAsync(EndPoint).WaitAsync(Bound);
            client.Shutdown(SocketShutdown.Send);
            await client.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(Bound);
        }
        catch (SocketException refusal) when (refusal.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            // Remembered already, from the call before or from a process before this one: that had the same addresses
            // (LoopbackBlock), and after the end of its ports the system gives listeners the same ports again.
        }
        finally
        {
            _remembering = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _accepting.WaitAsync(Bound);
        _listener.Dispose();
        _closing.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            try
            {
                using var connection = await _listener.AcceptSocketAsync(_closing.Token);
                if (_remembering)
                {
                    // Completes with the end of the client.
                    await connection.ReceiveAsync(new byte[1], SocketFlags.None, _closing.Token);
                    continue;
                }

                Volatile.Write(ref _port, ((IPEndPoint)connection.RemoteEndPoint!).Port);
                ConnectionEnds.Reset(connection);
            }
            catch (Exception) when (_closing.IsCancellationRequested)
            {
                // On Windows a cancellation that meets the begin of an operation of a socket ends it as aborted, not as cancelled.
                return;
            }
        }
    }
}
