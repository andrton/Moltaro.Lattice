using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The side of a proxy that its clients reach: it listens at an address of its own, which it puts into the settings of the
// connection, and gives each client to the proxy. Its end cancels Stopping and waits for the forwarding of every client,
// whose error it throws.
internal sealed class ProxyListener : IAsyncDisposable
{
    private readonly TcpListener _listener = new(LoopbackAddresses.Next(), 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _forwarding = [];
    private readonly Task _accepting;

    // The buffer, in bytes, is what the system takes from a client ahead of the proxy; null leaves it to the system.
    public ProxyListener(NpgsqlConnectionStringBuilder settings, Func<TcpClient, Task> forward, int? buffer = null)
    {
        if (buffer is { } size)
        {
            _listener.Server.ReceiveBufferSize = size;
        }

        SystemPort.Ask(_listener.Start);
        var address = (IPEndPoint)_listener.LocalEndpoint;
        settings.Host = address.Address.ToString();
        settings.Port = address.Port;
        Stopping = _stopping.Token;
        _accepting = AcceptAsync(forward);
    }

    public CancellationToken Stopping { get; }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();

        // None is added once the accepting has ended.
        await _accepting.WaitAsync(TestWait.Bound);
        await Task.WhenAll(_forwarding).WaitAsync(TestWait.Bound);
        _stopping.Dispose();
    }

    private async Task AcceptAsync(Func<TcpClient, Task> forward)
    {
        while (!Stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(Stopping);
            }
            catch (Exception error) when (Stopping.IsCancellationRequested ||
                error is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
            {
                // The proxy ended, or a client left before it was accepted.
                continue;
            }

            _forwarding.Add(forward(client));
        }
    }
}
