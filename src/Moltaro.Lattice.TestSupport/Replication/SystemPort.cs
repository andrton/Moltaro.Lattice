using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// Where a test asks the system for a port of its choice: a bind to port 0, or a connect of a socket or of a driver without a
// port. Windows gives these ports out by one counter, and refuses the one call that meets the end of it at a port some
// socket has bound, so the call is made once more here. A call that names its port does not pass here.
internal static class SystemPort
{
    public static void Ask(Action call)
    {
        try
        {
            call();
        }
        catch (Exception refusal) when (IsRefused(refusal))
        {
            call();
        }
    }

    public static async Task AskAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (Exception refusal) when (IsRefused(refusal))
        {
            await call();
        }
    }

    // Whether the failure is this refusal or holds it, among those of several hosts too.
    public static bool IsRefused(Exception? failure) => failure switch
    {
        null => false,
        SocketException error => error.SocketErrorCode == SocketError.NoBufferSpaceAvailable,
        AggregateException several => several.InnerExceptions.Any(IsRefused),
        _ => IsRefused(failure.InnerException),
    };
}
