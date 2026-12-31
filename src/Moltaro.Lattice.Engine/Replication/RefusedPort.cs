using System.Net.Sockets;

namespace Moltaro.Lattice.Replication;

// Windows gives out the ports it chooses by one counter, and refuses the one bind or connect that meets its end, 65534, while
// a socket has that port, with the error of a system out of buffers. A connect that goes on over the end is refused as an
// address in use when the system still remembers a connection from the first port to the same server, and its socket keeps that
// port. Whoever asks next gets a port, as measured on Windows 11 and Windows Server 2025: so who asked for a port asks once
// more, at once, a connect by a new socket, and a second refusal is the error it says.
internal static class RefusedPort
{
    // An address in use says to a bind that the port is taken.
    public static bool OfBind(SocketException failure) => failure.SocketErrorCode == SocketError.NoBufferSpaceAvailable;

    public static bool OfConnect(SocketException failure) => OfBind(failure) || failure.SocketErrorCode == SocketError.AddressAlreadyInUse;
}
