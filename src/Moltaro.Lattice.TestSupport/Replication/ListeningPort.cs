using System.Net;
using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.TestSupport.Replication;

// A port at an address of its own (LoopbackAddresses), held by a socket that listens, for the tests of a child that waits
// for its master: no master answers there, so a child given Address tries to reach its master and waits. EndAttemptAsync
// tells the test, without a sleep, that the child is in that wait. A master that opens at Address later takes Socket as
// its listener (EngineTestInputs.Listener), and reports Address, which is built as a master builds it. ClosedPort is the
// form that refuses the attempt of the child.
internal sealed class ListeningPort : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public ListeningPort()
    {
        SystemPort.Ask(() => _socket.Bind(new IPEndPoint(LoopbackAddresses.Next(), 0)));
        _socket.Listen();

        var bound = (IPEndPoint)_socket.LocalEndPoint!;
        Address = new UriBuilder("lattice", bound.Address.ToString(), bound.Port).Uri;
    }

    public Uri Address { get; }

    public Socket Socket => _socket;

    // Accepts the next attempt of a child to reach its master and ends it at once. A child counts a
    // connection that ends before its master replied as not reached: when this returns, the child has
    // begun its wait for the master and tries again after a pause. The end is a reset, which leaves no
    // closing handshake waiting on the port.
    public async Task EndAttemptAsync()
    {
        using var attempt = await _socket.AcceptAsync().WaitAsync(Bound);

        attempt.LingerState = new LingerOption(true, 0);
    }

    public void Dispose() => _socket.Dispose();
}
