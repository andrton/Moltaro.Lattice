using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// A TCP proxy in front of the PostgreSQL server that spoils the text of one statement of the next transaction a client
// sends, so that the server answers that statement with a syntax error and the others reach it as they were sent. It
// reads what the client sends message by message (PostgreSQL, "Message Formats"); the connections are not encrypted.
internal sealed class SpoilingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<TcpClient> _clients = [];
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
        settings.Host = "127.0.0.1";
        settings.Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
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

        await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            var server = new TcpClient();
            lock (_gate)
            {
                _clients.Add(client);
                _clients.Add(server);
            }

            _ = ForwardAsync(client, server);
        }
    }

    private async Task ForwardAsync(TcpClient client, TcpClient server)
    {
        try
        {
            await server.ConnectAsync(_host, _port, _stopping.Token);
            await Task.WhenAny(ToServerAsync(client.GetStream(), server.GetStream()),
                server.GetStream().CopyToAsync(client.GetStream(), _stopping.Token));
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // One side left.
        }

        client.Dispose();
        server.Dispose();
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
