using System.Net.Sockets;

namespace Moltaro.Lattice.Replication;

// Windows gives out the ports it chooses by one counter, and refuses the one bind or connect that meets its end, 65534, while
// a socket has that port, with the error of a system out of buffers. The next call gets a port, as measured on Windows 11 and
// Windows Server 2025: so who asked for a port asks once more, at once, and a second refusal is the error it says.
internal static class RefusedPort
{
    public static bool Is(SocketException failure) => failure.SocketErrorCode == SocketError.NoBufferSpaceAvailable;
}
