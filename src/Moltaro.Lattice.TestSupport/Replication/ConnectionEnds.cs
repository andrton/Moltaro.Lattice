using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// How a link between a child and its master ends a connection, and how it sees that one has ended.
internal static class ConnectionEnds
{
    // A failure of a socket that is the end of its connection and not a defect of the test.
    public static bool EndsAConnection(Exception exception) =>
        exception is OperationCanceledException or SocketException or ObjectDisposedException;

    public static void Reset(Socket socket)
    {
        try
        {
            // A linger of zero makes the close a reset.
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The socket has already ended.
        }

        socket.Dispose();
    }
}
