using System.Net;
using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// A port of the loopback interface held by a socket that is bound and does not listen, for the tests of
// a child whose master cannot be reached: a connection to Address is refused, and the child keeps trying.
// While the test holds the port no master that listens at port 0 takes it; on Linux a socket bound to it
// by its number could, and no test binds by its number a port it does not hold. A master that opens at
// Address later takes Socket as its listener (EngineTestInputs.Listener), so no port is ever free between
// the two. ListeningPort is the form that accepts the attempt of the child.
internal sealed class ClosedPort : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public ClosedPort()
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        Address = new Uri($"lattice://127.0.0.1:{((IPEndPoint)_socket.LocalEndPoint!).Port}");
    }

    public Uri Address { get; }

    public Socket Socket => _socket;

    public void Dispose() => _socket.Dispose();
}
