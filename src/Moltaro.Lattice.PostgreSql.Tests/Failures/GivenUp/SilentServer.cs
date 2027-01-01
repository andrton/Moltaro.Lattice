using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// Plays a PostgreSQL server, over TLS when asked, up to the statement at which it falls silent: from then on the system takes
// new connections and the bytes of that one until its buffers are full, and nobody answers there. A connection opened before
// has its answers still. It knows the first command of a connection of the provider (StoreConnection.ConnectAsync) alone.
// Disposed, it resets every connection.
internal sealed class SilentServer : IAsyncDisposable
{
    // The codes of the requests that a client can send in place of its first message.
    private const int TlsRequest = 80877103;
    private const int GssRequest = 80877104;

    private readonly TcpListener _listener = new(LoopbackAddresses.Next(), 0);
    private readonly X509Certificate2? _certificate;
    private readonly ConcurrentBag<Socket> _sockets = [];
    private readonly CancellationTokenSource _ending = new();
    private readonly TaskCompletionSource _silent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _askedToCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _accepting;
    private volatile string? _silentAt;

    public SilentServer(bool encrypted)
    {
        // What the system takes for a server that reads no more, so that a large send comes to a stop.
        _listener.Server.ReceiveBufferSize = 64 * 1024;
        SystemPort.Ask(_listener.Start);
        var address = (IPEndPoint)_listener.LocalEndpoint;
        _certificate = encrypted ? Certificate(address.Address) : null;
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = address.Address.ToString(),
            Port = address.Port,
            Username = "nobody",
            Password = "none",
            Database = "none",
            Pooling = false,

            // The driver waits so long for the answer to its cancel request.
            Timeout = 600,
            CommandTimeout = 0,
            CancellationTimeout = -1,
            GssEncryptionMode = GssEncryptionMode.Disable,
            SslMode = encrypted ? SslMode.Require : SslMode.Disable,
        }.ConnectionString + ";Server Compatibility Mode=NoTypeLoading";
        _accepting = AcceptAsync();
    }

    public string ConnectionString { get; }

    // The part of the connection string that no other server has.
    public string Settings => $"Host={((IPEndPoint)_listener.LocalEndpoint).Address};Port={((IPEndPoint)_listener.LocalEndpoint).Port};";

    // Once a statement has come that nobody answers.
    public Task Silent => _silent.Task;

    // The first statement from now on that holds the text is not answered, and nothing after it.
    public void FallSilentAt(string text) => _silentAt = text;

    // Whether a cancel request reaches the silent server: nothing else connects to it then.
    public async Task<bool> IsAskedToCancelAsync()
    {
        await _askedToCancel.Task.WaitAsync(TestWait.Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return _askedToCancel.Task.IsCompleted;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ending.IsCancellationRequested)
        {
            return;
        }

        // Its last client ends the accepting: a cancelled accept can lose a connection that Windows has made already, and the
        // client of that one would wait for ever.
        await _ending.CancelAsync();
        using (await SystemPort.ConnectAsync(_listener.LocalEndpoint))
        {
            await _accepting;
        }

        _listener.Stop();
        foreach (var socket in _sockets)
        {
            socket.Close(0);
        }

        _certificate?.Dispose();
    }

    private async Task AcceptAsync()
    {
        List<Task> serving = [];
        while (!_ending.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener.AcceptSocketAsync();
                _sockets.Add(socket);
                if (_silent.Task.IsCompleted)
                {
                    _askedToCancel.TrySetResult();
                }

                serving.Add(ServeAsync(socket));
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // The client left before it was accepted.
            }
        }

        await Task.WhenAll(serving);
    }

    private async Task ServeAsync(Socket socket)
    {
        try
        {
            await UntilSilentAsync();
            Stream stream = new NetworkStream(socket);
            var head = new byte[8];
            while (true)
            {
                await stream.ReadExactlyAsync(head, _ending.Token);
                var code = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4));
                if (code is not (TlsRequest or GssRequest))
                {
                    break;
                }

                var accepted = code == TlsRequest && _certificate is not null;
                await stream.WriteAsync(new[] { (byte)(accepted ? 'S' : 'N') }, _ending.Token);
                if (accepted)
                {
                    var encrypted = new SslStream(stream);
                    await encrypted.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _ending.Token);
                    stream = encrypted;
                }
            }

            await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32BigEndian(head) - head.Length], _ending.Token);
            await stream.WriteAsync(Join(
                Message('R', Number(0)),
                Message('S', Text("server_version"), Text("18.0")),
                Message('S', Text("client_encoding"), Text("UTF8")),
                Message('S', Text("standard_conforming_strings"), Text("on")),
                Message('K', Number(1), Number(2)),
                Ready()), _ending.Token);
            await AnswerAsync(stream);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The client left, or the server ends.
        }
    }

    // Reads the messages of the client and answers them together at each Sync.
    private async Task AnswerAsync(Stream stream)
    {
        using var output = new MemoryStream();
        var statement = "";
        var head = new byte[5];
        while (true)
        {
            await stream.ReadExactlyAsync(head, _ending.Token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1)) - 4];
            await stream.ReadExactlyAsync(body, _ending.Token);
            switch ((char)head[0])
            {
                case 'P':
                    var named = Array.IndexOf(body, (byte)0) + 1;
                    statement = Encoding.UTF8.GetString(body, named, Array.IndexOf(body, (byte)0, named) - named);
                    if (_silentAt is { } text && statement.Contains(text, StringComparison.Ordinal))
                    {
                        _silent.TrySetResult();
                        await UntilSilentAsync();
                    }

                    output.Write(Message('1'));
                    break;

                case 'B':
                    output.Write(Message('2'));
                    break;

                case 'E':
                    output.Write(Answer(statement));
                    break;

                case 'S':
                    output.Write(Ready());
                    await stream.WriteAsync(output.ToArray(), _ending.Token);
                    output.SetLength(0);
                    break;

                case 'X':
                    return;
            }
        }
    }

    // Once the server is silent this does not return before its end.
    private Task UntilSilentAsync() => _silent.Task.IsCompleted ? Task.Delay(Timeout.Infinite, _ending.Token) : Task.CompletedTask;

    private static byte[] Answer(string statement)
    {
        if (statement.Contains("pg_is_in_recovery", StringComparison.Ordinal))
        {
            return Join(
                Message('T', Short(3), Column("recovering", 16, 1), Column("pid", 23, 4), Column("started", 1184, 8)),
                Message('D', Short(3), Number(1), [0], Number(4), Number(7), Number(8), new byte[8]),
                Message('C', Text("SELECT 1")));
        }

        return Join(
            Message('T', Short(3), Column("name", 25, -1), Column("setting", 25, -1), Column("value", 25, -1)),
            Message('C', Text("SELECT 0")));
    }

    // For the address given. Windows takes no key for TLS that is only in memory, so it comes from a PKCS#12.
    private static X509Certificate2 Certificate(IPAddress address)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=silent", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private static byte[] Ready() => Message('Z', "I"u8.ToArray());

    private static byte[] Column(string name, int type, short size) =>
        Join(Text(name), Number(0), Short(0), Number(type), Short(size), Number(-1), Short(1));

    private static byte[] Message(char code, params byte[][] parts)
    {
        var body = Join(parts);
        return Join([(byte)code], Number(body.Length + 4), body);
    }

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(part => part)];

    private static byte[] Text(string value) => [.. Encoding.UTF8.GetBytes(value), 0];

    private static byte[] Number(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Short(short value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        return bytes;
    }
}
