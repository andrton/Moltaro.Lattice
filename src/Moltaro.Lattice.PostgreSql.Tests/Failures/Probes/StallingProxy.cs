using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A TCP proxy in front of the PostgreSQL server of the probes that can delay what a client sends, as a network
// that holds segments and delivers them late does. Stall holds every byte a client of an open connection sends
// from then on and closes each new connection at once; a client that gives up leaves its connection to the server
// open, with what it sent held. Restore lets new connections through again and keeps holding the stalled ones.
// Release delivers the held bytes and then ends each stalled connection whose client has left, as its FIN arrives.
internal sealed class StallingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly List<Pair> _pairs = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private bool _refusing;

    public StallingProxy(string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        _host = settings.Host!;
        _port = settings.Port;
        _listener.Start();
        settings.Host = "127.0.0.1";
        settings.Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        ConnectionString = settings.ConnectionString;
        _accepting = AcceptAsync();
    }

    public string ConnectionString { get; }

    // The stalled connections whose client has closed its side.
    public int Abandoned
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Count(pair => pair.Held && pair.ClientGone);
            }
        }
    }

    // The connections the proxy forwards or holds.
    public int Connections
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Count;
            }
        }
    }

    // The bytes held for the server.
    public long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Sum(pair => pair.Pending.Length);
            }
        }
    }

    public void Stall()
    {
        lock (_gate)
        {
            _refusing = true;
            foreach (var pair in _pairs)
            {
                pair.Held = true;
            }
        }
    }

    // As Stall, for the connection opened last that the server has answered. A client of another test can reach the
    // port after it, as a child does that dials the port its master freed; it speaks no PostgreSQL, and the server
    // ends its connection without an answer.
    public void StallLast()
    {
        lock (_gate)
        {
            _refusing = true;
            _pairs.Last(pair => pair.Answered).Held = true;
        }
    }

    public void Restore()
    {
        lock (_gate)
        {
            _refusing = false;
        }
    }

    public async Task ReleaseAsync()
    {
        List<Pair> held;
        lock (_gate)
        {
            held = _pairs.Where(pair => pair.Held).ToList();
        }

        foreach (var pair in held)
        {
            byte[] pending;
            bool gone;
            lock (_gate)
            {
                pending = pair.Pending.ToArray();
                pair.Pending.SetLength(0);
                pair.Held = false;
                gone = pair.ClientGone;
            }

            try
            {
                if (pending.Length > 0)
                {
                    await pair.Server.GetStream().WriteAsync(pending);
                }

                if (gone)
                {
                    pair.Server.Client.Shutdown(SocketShutdown.Send);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
            {
                // The server ended the connection.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        lock (_gate)
        {
            foreach (var pair in _pairs)
            {
                pair.Client.Dispose();
                pair.Server.Dispose();
            }

            _pairs.Clear();
        }

        await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            _ = ForwardAsync(client);
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        lock (_gate)
        {
            if (_refusing)
            {
                client.Dispose();
                return;
            }
        }

        var server = new TcpClient();
        try
        {
            await server.ConnectAsync(_host, _port, _stopping.Token);
        }
        catch (Exception)
        {
            client.Dispose();
            server.Dispose();
            return;
        }

        var pair = new Pair(client, server);
        lock (_gate)
        {
            _pairs.Add(pair);
        }

        var toServer = ToServerAsync(pair);
        var toClient = ToClientAsync(pair);
        await Task.WhenAll(toServer, toClient);
        lock (_gate)
        {
            _pairs.Remove(pair);
        }

        client.Dispose();
        server.Dispose();
    }

    private async Task ToServerAsync(Pair pair)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await pair.Client.GetStream().ReadAsync(buffer, _stopping.Token);
                if (read == 0)
                {
                    break;
                }

                bool held;
                lock (_gate)
                {
                    held = pair.Held;
                    if (held)
                    {
                        pair.Pending.Write(buffer, 0, read);
                    }
                }

                if (!held)
                {
                    await pair.Server.GetStream().WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The client left.
        }

        bool stillHeld;
        lock (_gate)
        {
            pair.ClientGone = true;
            stillHeld = pair.Held;
        }

        if (!stillHeld)
        {
            try
            {
                pair.Server.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                // Already ended.
            }
        }
    }

    private async Task ToClientAsync(Pair pair)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await pair.Server.GetStream().ReadAsync(buffer, _stopping.Token);
                if (read == 0)
                {
                    break;
                }

                lock (_gate)
                {
                    pair.Answered = true;
                }

                try
                {
                    await pair.Client.GetStream().WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
                }
                catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // The client left; what the server says is dropped until the server ends the connection.
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The server ended the connection.
        }

        try
        {
            pair.Client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Already ended.
        }
    }

    private sealed class Pair(TcpClient client, TcpClient server)
    {
        public TcpClient Client { get; } = client;
        public TcpClient Server { get; } = server;
        public MemoryStream Pending { get; } = new();
        public bool Held { get; set; }
        public bool Answered { get; set; }
        public bool ClientGone { get; set; }
    }
}
