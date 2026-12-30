using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Diagnostics;

namespace Moltaro.Lattice.TestSupport.Replication;

// What a test says when a master, a child or a relay does not open for a reason its failure alone does not tell: the system
// refused the socket, or the master did not let the child through in time. The failure is rethrown with the same type and
// code, the original as its inner exception and what was seen of the cause in its message, so that the output kept of a
// failed run explains it. For diagnosis only: the one refusal that a second ask mends, of a port the system chooses, is asked
// again before it comes here, by the engine and by SystemPort.
internal static class ListenFailure
{
    // Awaits the open of a master that listens. A LatticeException whose inner exception is a SocketException goes on with
    // the error of the socket and the state of the system. Every other outcome passes unchanged.
    public static async Task ExplainAsync(Task open)
    {
        try
        {
            await open;
        }
        catch (LatticeException exception) when (exception.InnerException is SocketException refused)
        {
            throw Refused(exception, refused);
        }
    }

    // Awaits the open of a child. A refused socket is told as ExplainAsync tells it. An open that ends with Unavailable, or
    // with the bound of the test, goes on with what the caller can say of the master and the state of the system.
    public static async Task ExplainChildAsync(Task open, Func<Task<string>>? master = null)
    {
        try
        {
            await open;
        }
        catch (LatticeException exception) when (exception.InnerException is SocketException refused)
        {
            throw Refused(exception, refused);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            throw new LatticeException(exception.Error, $"{exception.Message} {await DescribeAsync(master)}", exception);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"{exception.Message} {await DescribeAsync(master)}", exception);
        }
    }

    // The error the system reported for the socket, and what the system had left.
    public static string Describe(SocketException refused) =>
        $"The socket error is {refused.SocketErrorCode} (native {refused.NativeErrorCode}). {SystemState.Describe()}";

    private static LatticeException Refused(LatticeException exception, SocketException refused) =>
        new(exception.Error, $"{exception.Message} {Describe(refused)}", exception);

    private static async Task<string> DescribeAsync(Func<Task<string>>? master) =>
        master is null ? SystemState.Describe() : $"{await master()} {SystemState.Describe()}";
}
