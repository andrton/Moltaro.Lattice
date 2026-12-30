using System.Net;
using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// A port at an address of its own (LoopbackAddresses), held by a socket that is bound and does not listen, for the tests
// of a child whose master cannot be reached: a connection to Address is refused, and the child keeps trying. A master
// that opens at Address later takes Socket as its listener (EngineTestInputs.Listener). ListeningPort is the form that
// accepts the attempt of the child.
internal sealed class ClosedPort : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public ClosedPort()
    {
        SystemPort.Ask(() => _socket.Bind(new IPEndPoint(LoopbackAddresses.Next(), 0)));

        Address = new Uri($"lattice://{_socket.LocalEndPoint}");
    }

    public Uri Address { get; }

    public Socket Socket => _socket;

    public void Dispose() => _socket.Dispose();
}
