using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The proxy in front of a plain server: an action at a byte (NetworkProxy.AtByte) stops no other connection, and it runs
// whatever becomes of the write that brings the server there.
public sealed class NetworkProxyTests
{
    private const int Step = 16 * 1024;

    // Far more than the sockets hold of what the server does not read.
    private const int Most = 64 * 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_connection_that_stands_still_at_the_byte_of_an_action_does_not_stop_a_new_one()
    {
        using var server = Listen();
        await using var proxy = Before(server);
        await using var standing = await ConnectAsync(proxy, server);
        var (sent, ran) = await FillAsync(proxy, standing.Client);

        await using var other = await ConnectAsync(proxy, server);
        await other.Client.WriteAsync(new byte[1], Token);
        await other.Server.ReadExactlyAsync(new byte[1], Token).AsTask().WaitAsync(TestWait.Bound, Token);

        // The write that reached the byte ends once the server reads, and the action runs behind it.
        await standing.Server.ReadExactlyAsync(new byte[sent], Token).AsTask().WaitAsync(TestWait.Bound, Token);
        await ran.WaitAsync(TestWait.Bound, Token);
    }

    [Fact]
    public async Task An_action_at_a_byte_runs_also_when_the_server_has_ended_the_connection()
    {
        using var server = Listen();
        await using var proxy = Before(server);
        await using var connection = await ConnectAsync(proxy, server);

        // Only a byte that has passed shows that the proxy has its connection to the server: a reset before that fails the
        // connect of the proxy, and then no connection reaches the byte of the action.
        await connection.Client.WriteAsync(new byte[1], Token);
        await connection.Server.ReadExactlyAsync(new byte[1], Token).AsTask().WaitAsync(TestWait.Bound, Token);

        // With a reset, so that the next write to it fails: the socket, since its stream would end it in order first.
        connection.Server.Socket.LingerState = new LingerOption(true, 0);
        connection.Server.Socket.Dispose();
        Assert.Equal(0, await connection.Client.ReadAsync(new byte[1], Token).AsTask().WaitAsync(TestWait.Bound, Token));

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AtByte(1, ran.SetResult);
        await connection.Client.WriteAsync(new byte[1], Token);
        await ran.Task.WaitAsync(TestWait.Bound, Token);
    }

    [Fact]
    public async Task Of_a_silent_connection_neither_side_hears_anything_until_it_is_cut_and_a_new_one_passes()
    {
        using var server = Listen();
        await using var proxy = Before(server);
        await using var silent = await ConnectAsync(proxy, server);
        await silent.Server.WriteAsync(new byte[1], Token);
        await silent.Client.ReadExactlyAsync(new byte[1], Token).AsTask().WaitAsync(TestWait.Bound, Token);
        proxy.SilenceLast();

        // The server says something and leaves, and the client sends until its system is full.
        await silent.Server.WriteAsync(new byte[1], Token);
        await silent.Server.DisposeAsync();
        var heard = silent.Client.ReadAsync(new byte[1], Token).AsTask();
        var sent = SendAllAsync(silent.Client);

        await using var other = await ConnectAsync(proxy, server);
        await other.Client.WriteAsync(new byte[1], Token);
        await other.Server.ReadExactlyAsync(new byte[1], Token).AsTask().WaitAsync(TestWait.Bound, Token);
        Assert.False(heard.IsCompleted, "The client heard something of the silent connection.");
        Assert.False(sent.IsCompleted, "The silent connection took everything.");

        proxy.CutSilent();
        await Eventually.EndsAsync(heard);
        Assert.NotNull(await Eventually.EndsAsync(sent));

        // In steps: the system can take one write of any size.
        static async Task SendAllAsync(NetworkStream client)
        {
            for (var sent = 0; sent < Most; sent += Step)
            {
                await client.WriteAsync(new byte[Step], Token);
            }
        }
    }

    // Sends until the write that reaches the byte of an action stands still, and returns what was sent and the run of that
    // action. A write that is only slow passes for one that stands still, which makes the test weaker and fails nothing.
    private static async Task<(int Sent, Task Ran)> FillAsync(NetworkProxy proxy, NetworkStream client)
    {
        for (var sent = Step; sent <= Most; sent += Step)
        {
            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.AtByte(Step, ran.SetResult);
            await client.WriteAsync(new byte[Step], Token).AsTask().WaitAsync(TestWait.Bound, Token);
            if (await Task.WhenAny(ran.Task, Task.Delay(TimeSpan.FromMilliseconds(200), Token)) != ran.Task)
            {
                return (sent, ran.Task);
            }
        }

        throw new InvalidOperationException("The sockets took everything that the server did not read.");
    }

    private static TcpListener Listen()
    {
        var server = new TcpListener(LoopbackAddresses.Next(), 0);
        server.Server.ReceiveBufferSize = Step;
        SystemPort.Ask(server.Start);
        return server;
    }

    private static NetworkProxy Before(TcpListener server)
    {
        var address = (IPEndPoint)server.LocalEndpoint;
        return new NetworkProxy(new NpgsqlConnectionStringBuilder { Host = address.Address.ToString(), Port = address.Port }.ConnectionString);
    }

    private static async Task<Connection> ConnectAsync(NetworkProxy proxy, TcpListener server)
    {
        var settings = new NpgsqlConnectionStringBuilder(proxy.ConnectionString);
        var client = await SystemPort.ConnectAsync(new IPEndPoint(IPAddress.Parse(settings.Host!), settings.Port), token: Token);
        var accepted = await server.AcceptSocketAsync(Token).AsTask().WaitAsync(TestWait.Bound, Token);
        return new Connection(new NetworkStream(client, ownsSocket: true), new NetworkStream(accepted, ownsSocket: true));
    }

    // Both ends of a connection through the proxy.
    private sealed record Connection(NetworkStream Client, NetworkStream Server) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
