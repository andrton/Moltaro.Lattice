using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// A connection with the buffers of the handshake, and its peer, a plain socket, over loopback.
internal sealed class ConnectedPeer : IDisposable
{
    private readonly Socket _peer;

    private readonly SocketAsks? _asks;

    private ConnectedPeer(Socket peer, Socket socket, SocketAsks? asks)
    {
        _peer = peer;
        _asks = asks;
        Socket = socket;
        Connection = new FrameConnection(socket, new MemoryBudget(), sendDeadline: null, beforeMasterSend: asks is null ? null : asks.BeforeSendAsync,
            checkDelivery: null, receive: asks is null ? null : asks.ReceiveAsync);
    }

    // The socket of the connection.
    public Socket Socket { get; }

    public FrameConnection Connection { get; }

    // With asks, what the connection asks of its socket goes through them.
    public static async Task<ConnectedPeer> ConnectAsync(SocketAsks? asks = null)
    {
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(() => listener.Start(1));
        var peer = await SystemPort.ConnectAsync(listener.LocalEndpoint).WaitAsync(Bound);
        peer.NoDelay = true;

        return new ConnectedPeer(peer, await listener.AcceptSocketAsync().WaitAsync(Bound), asks);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            bytes = bytes[await _peer.SendAsync(bytes, SocketFlags.None).AsTask().WaitAsync(Bound)..];
        }
    }

    // Begins the operation of the connection. A send waits: the peer reads nothing, and the system holds more for it than it
    // takes.
    public Task Begin(ConnectionOperationEnum operation, CancellationToken token)
    {
        if (operation is ConnectionOperationEnum.Send or ConnectionOperationEnum.SendPart)
        {
            FillTheWay();
            Connection.Add(FrameKindEnum.Heartbeat, 0, []);
        }

        return operation switch
        {
            ConnectionOperationEnum.ReceiveAhead => Connection.ReceiveAheadAsync(token),
            ConnectionOperationEnum.WaitForPeer => Connection.WaitForPeerAsync(token),
            ConnectionOperationEnum.Receive => Connection.ReceiveAsync(reading: null, token).AsTask(),
            ConnectionOperationEnum.ReceiveWithReading => ReceiveWithReadingAsync(token),
            ConnectionOperationEnum.Send => Connection.SendAsync(token).AsTask(),
            _ => Connection.SendPartAsync(Connection.TakeOutgoing(), _asks is null ? null : _asks.SendAsync, token).AsTask(),
        };
    }

    // How many bytes the peer receives, 0 at the end of the connection; SocketException for a reset.
    public Task<int> ReceiveAsync() => _peer.ReceiveAsync(new byte[1], SocketFlags.None);

    public async Task ActAsync(PeerActEnum act)
    {
        switch (act)
        {
            case PeerActEnum.Byte:
                await SendAsync(new byte[] { 1 });
                break;
            case PeerActEnum.End:
                _peer.Shutdown(SocketShutdown.Send);
                break;
            default:
                _peer.LingerState = new LingerOption(true, 0);
                _peer.Close();
                break;
        }
    }

    public void Dispose()
    {
        Connection.Dispose();
        _peer.Dispose();
    }

    private async Task ReceiveWithReadingAsync(CancellationToken token)
    {
        await using var reading = new ReadProgress(new StillTime(), TimeSpan.FromSeconds(30), token);
        await Connection.ReceiveAsync(reading, token);
    }

    // Windows takes a send whole while it holds less than its send buffer: a part far larger than the buffers of both sides
    // leaves no room behind it.
    private void FillTheWay()
    {
        var part = new byte[1024 * 1024];
        Socket.Blocking = false;

        SocketError error;
        do
        {
            Socket.Send(part, 0, part.Length, SocketFlags.None, out error);
        }
        while (error == SocketError.Success);

        Socket.Blocking = true;
    }
}
