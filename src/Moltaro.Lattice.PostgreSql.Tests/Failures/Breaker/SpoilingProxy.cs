using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// A TCP proxy in front of the PostgreSQL server that spoils the text of one statement of the next transaction a client
// sends, so that the server answers that statement with a syntax error and the others reach it as they were sent. It
// reads what the client sends message by message (PostgreSQL, "Message Formats"); the connections are not encrypted. An
// error of the proxy that is not the loss of a peer ends the connection it met and fails DisposeAsync.
internal sealed class SpoilingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(LoopbackAddresses.Next(), 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<TcpClient> _clients = [];
    private readonly List<Task> _forwarding = [];
    private readonly Lock _gate = new();
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;
    private int _target;
    private volatile string? _spoiled;

    public SpoilingProxy(string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        _host = settings.Host!;
        _port = settings.Port;
        _listener.Start();
        var address = (IPEndPoint)_listener.LocalEndpoint;
        settings.Host = address.Address.ToString();
        settings.Port = address.Port;
        settings.SslMode = SslMode.Disable;
        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        ConnectionString = settings.ConnectionString;
        _accepting = AcceptAsync();
    }

    public string ConnectionString { get; }

    // The first word of the statement spoiled since Arm; null when the transaction had fewer statements or none began.
    public string? Spoiled => _spoiled;

    // Spoils the statement of the place given, 1 for its BEGIN, in the next transaction any client begins.
    public void Arm(int statement)
    {
        _spoiled = null;
        Volatile.Write(ref _target, statement);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        lock (_gate)
        {
            _clients.ForEach(client => client.Dispose());
        }

        // None is added once the accepting has ended.
        await _accepting.WaitAsync(TestWait.Bound);
        await Task.WhenAll(_forwarding).WaitAsync(TestWait.Bound);
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            }
            catch (Exception error) when (_stopping.IsCancellationRequested ||
                error is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
            {
                // The proxy ended, or a client left before it was accepted.
                continue;
            }

            var server = new TcpClient();
            lock (_gate)
            {
                _clients.Add(client);
                _clients.Add(server);
            }

            _forwarding.Add(ForwardAsync(client, server));
        }
    }

    private async Task ForwardAsync(TcpClient client, TcpClient server)
    {
        try
        {
            await server.ConnectAsync(_host, _port, _stopping.Token);
            var toServer = UntilOneLeavesAsync(ToServerAsync(client.GetStream(), server.GetStream()));
            var toClient = UntilOneLeavesAsync(server.GetStream().CopyToAsync(client.GetStream(), _stopping.Token));
            await Task.WhenAny(toServer, toClient);
            client.Dispose();
            server.Dispose();
            await Task.WhenAll(toServer, toClient);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The server is not there, or the proxy ended.
        }
        finally
        {
            client.Dispose();
            server.Dispose();
        }
    }

    private static async Task UntilOneLeavesAsync(Task copying)
    {
        try
        {
            await copying;
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // One side left.
        }
    }

    private async Task ToServerAsync(NetworkStream client, NetworkStream server)
    {
        // The first message, of the startup or of a cancel request, has no type.
        await PassAsync(client, server, typed: false);

        // The target of the transaction in progress and the statements of it that have passed; 0 outside one.
        var target = 0;
        var passed = 0;
        while (true)
        {
            var message = await ReadAsync(client, typed: true);
            if (message[0] == (byte)'P')
            {
                var text = 5 + message.AsSpan(5).IndexOf((byte)0) + 1;
                var word = Word(message.AsSpan(text));
                if (word is "BEGIN" or "START" && Interlocked.Exchange(ref _target, 0) is > 0 and var armed)
                {
                    (target, passed) = (armed, 0);
                }

                if (target != 0 && ++passed == target)
                {
                    message[text] = (byte)'!';
                    _spoiled = word;
                    target = 0;
                }
                else if (word == "COMMIT")
                {
                    target = 0;
                }
            }

            await server.WriteAsync(message, _stopping.Token);
        }
    }

    private async Task PassAsync(NetworkStream client, NetworkStream server, bool typed) =>
        await server.WriteAsync(await ReadAsync(client, typed), _stopping.Token);

    // One whole message: its type, unless it is the first, its length, which counts itself, and its body.
    private async Task<byte[]> ReadAsync(NetworkStream client, bool typed)
    {
        var head = new byte[typed ? 5 : 4];
        await client.ReadExactlyAsync(head, _stopping.Token);
        var length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(head.Length - 4));
        var message = new byte[head.Length - 4 + length];
        head.CopyTo(message, 0);
        await client.ReadExactlyAsync(message.AsMemory(head.Length), _stopping.Token);
        return message;
    }

    private static string Word(ReadOnlySpan<byte> text)
    {
        var end = text.IndexOfAny((byte)0, (byte)' ', (byte)'\n');
        return Encoding.ASCII.GetString(text[..end]);
    }
}
