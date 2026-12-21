using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A TCP proxy in front of the PostgreSQL server of the tests that slows, holds, drops, refuses or ends what passes, as
// a network does, without touching the server. ConnectionString is the given one with the address of the proxy. The
// gate protects the connections and what the proxy does with them; the sockets are read and written outside it.
internal sealed class NetworkProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly List<Pair> _pairs = [];
    private readonly List<TcpClient> _unanswered = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private bool _refusing;
    private bool _receiving = true;
    private bool _droppingReplies;
    private bool _spoilingBegin;
    private long? _bytesPerSecond;
    private long _forwarded;

    public NetworkProxy(string connectionString)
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

    // The bytes taken from the clients of every connection so far.
    public long Forwarded
    {
        get
        {
            lock (_gate)
            {
                return _forwarded;
            }
        }
    }

    // The most bytes a second the proxy takes from the client of each connection, counted from when it is set; null
    // for no limit.
    public long? BytesPerSecond
    {
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = value;
                foreach (var pair in _pairs)
                {
                    pair.Since = Stopwatch.GetTimestamp();
                    pair.Taken = 0;
                }
            }
        }
    }

    // Takes nothing more from the clients and holds new connections without an answer, as a silent network does.
    public void StopReceiving()
    {
        lock (_gate)
        {
            _receiving = false;
        }
    }

    // Drops what the server sends.
    public void DropReplies()
    {
        lock (_gate)
        {
            _droppingReplies = true;
        }
    }

    // Spoils the next BEGIN a client sends, so that the server refuses that statement alone. BeginSpoiled tells that it
    // has.
    public void SpoilBegin()
    {
        lock (_gate)
        {
            _spoilingBegin = true;
        }
    }

    public bool BeginSpoiled { get; private set; }

    // Closes each new connection at once and leaves those that are open.
    public void Refuse()
    {
        lock (_gate)
        {
            _refusing = true;
        }
    }

    // Holds what the clients send, until Release, and closes new connections.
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

    // New connections pass again, those held without an answer are closed, and the clients are read again.
    public void Restore()
    {
        List<TcpClient> unanswered;
        lock (_gate)
        {
            _refusing = false;
            _receiving = true;
            unanswered = [.. _unanswered];
            _unanswered.Clear();
        }

        foreach (var client in unanswered)
        {
            client.Dispose();
        }
    }

    // Ends every connection and closes each new one at once until Restore: the server is out of reach.
    public void Cut()
    {
        List<Pair> pairs;
        lock (_gate)
        {
            _refusing = true;
            pairs = [.. _pairs];
        }

        foreach (var pair in pairs)
        {
            pair.Client.Dispose();
            pair.Server.Dispose();
        }
    }

    // Delivers what Stall held, and ends the connections whose client has left.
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

            foreach (var client in _unanswered)
            {
                client.Dispose();
            }

            _pairs.Clear();
            _unanswered.Clear();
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

            if (!_receiving)
            {
                _unanswered.Add(client);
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

        // A connection that a cut or a stall meets while the proxy dials the server is new, and closed.
        var pair = new Pair(client, server);
        bool refused;
        lock (_gate)
        {
            refused = _refusing;
            if (!refused)
            {
                _pairs.Add(pair);
            }
        }

        if (refused)
        {
            client.Dispose();
            server.Dispose();
            return;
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
                var allowed = await AllowanceAsync(pair, buffer.Length);
                var read = await pair.Client.GetStream().ReadAsync(buffer.AsMemory(0, allowed), _stopping.Token);
                if (read == 0)
                {
                    break;
                }

                bool held;
                lock (_gate)
                {
                    pair.Taken += read;
                    _forwarded += read;
                    Spoil(buffer.AsSpan(0, read));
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

    // Under the gate: a BEGIN opens the message of its batch, so it lies whole in what one read took.
    private void Spoil(Span<byte> taken)
    {
        var begin = _spoilingBegin ? taken.IndexOf("BEGIN\0"u8) : -1;
        if (begin >= 0)
        {
            "BEGIM"u8.CopyTo(taken[begin..]);
            _spoilingBegin = false;
            BeginSpoiled = true;
        }
    }

    // Waits until the proxy may take more from the client of the connection, and returns how much: nothing while it
    // has stopped receiving, what the rate allows since it was set, and a whole buffer without a rate.
    private async Task<int> AllowanceAsync(Pair pair, int most)
    {
        while (true)
        {
            long allowed;
            lock (_gate)
            {
                allowed = !_receiving
                    ? 0
                    : _bytesPerSecond is { } rate
                        ? (long)(rate * Stopwatch.GetElapsedTime(pair.Since).TotalSeconds) - pair.Taken
                        : most;
            }

            if (allowed > 0)
            {
                return (int)Math.Min(allowed, most);
            }

            await Task.Delay(1, _stopping.Token);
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

                bool dropping;
                lock (_gate)
                {
                    pair.Answered = true;
                    dropping = _droppingReplies;
                }

                if (dropping)
                {
                    continue;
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

        // Since when the rate counts, and what the proxy has taken from the client since.
        public long Since { get; set; } = Stopwatch.GetTimestamp();
        public long Taken { get; set; }
    }
}
