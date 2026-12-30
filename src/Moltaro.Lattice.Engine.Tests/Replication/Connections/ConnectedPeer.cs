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

    private ConnectedPeer(Socket peer, Socket socket)
    {
        _peer = peer;
        Socket = socket;
        Connection = new FrameConnection(socket, new MemoryBudget(), sendDeadline: null, beforeMasterSend: null, checkDelivery: null);
    }

    // The socket of the connection.
    public Socket Socket { get; }

    public FrameConnection Connection { get; }

    public static async Task<ConnectedPeer> ConnectAsync()
    {
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(() => listener.Start(1));
        var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await SystemPort.AskAsync(() => peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint)).WaitAsync(Bound);

        return new ConnectedPeer(peer, await listener.AcceptSocketAsync().WaitAsync(Bound));
    }

    public async Task SendAsync(ReadOnlyMemory<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            bytes = bytes[await _peer.SendAsync(bytes, SocketFlags.None).AsTask().WaitAsync(Bound)..];
        }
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
}
