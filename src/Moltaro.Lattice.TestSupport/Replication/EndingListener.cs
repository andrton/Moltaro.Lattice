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
            Socket connection;
            try
            {
                connection = await _listener.AcceptSocketAsync(_closing.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Volatile.Write(ref _port, ((IPEndPoint)connection.RemoteEndPoint!).Port);
            ConnectionEnds.Reset(connection);
        }
    }
}
