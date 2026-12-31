using System.Net;
using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// Where a test asks the system for a port of its choice: a bind to port 0, or a connect of a socket or of a driver without a
// port. Windows refuses one such call in a round of its ports and gives the next one a port, so the call is made once more
// here (docs/design/milestone-1-engine-contract.md, "Where it listens"). A call that names its port does not pass here.
internal static class SystemPort
{
    // For a bind an address in use is no refusal: the port is taken.
    public static void Ask(Action bind)
    {
        try
        {
            bind();
        }
        catch (Exception refusal) when (Holds(refusal, SocketError.NoBufferSpaceAvailable))
        {
            bind();
        }
    }

    // Each call connects by a socket of its own, as the open of a driver does: one that was refused is refused again.
    public static async Task AskAsync(Func<Task> connect)
    {
        try
        {
            await connect();
        }
        catch (Exception refusal) when (IsRefused(refusal))
        {
            await connect();
        }
    }

    // A socket connected to the server. A receive buffer is set before the connect; null leaves it to the system.
    public static async Task<Socket> ConnectAsync(EndPoint server, int? receiveBuffer = null, CancellationToken token = default)
    {
        Socket? connected = null;
        await AskAsync(async () =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (receiveBuffer is { } bytes)
                {
                    socket.ReceiveBufferSize = bytes;
                }

                await socket.ConnectAsync(server, token);
                connected = socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        });
        return connected!;
    }

    // Whether the failure is the refusal of a connect or holds it, among those of several hosts too.
    public static bool IsRefused(Exception? failure) =>
        Holds(failure, SocketError.NoBufferSpaceAvailable) || Holds(failure, SocketError.AddressAlreadyInUse);

    private static bool Holds(Exception? failure, SocketError refusal) => failure switch
    {
        null => false,
        SocketException error => error.SocketErrorCode == refusal,
        AggregateException several => several.InnerExceptions.Any(inner => Holds(inner, refusal)),
        _ => Holds(failure.InnerException, refusal),
    };
}
