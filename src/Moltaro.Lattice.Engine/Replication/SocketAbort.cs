using System.Net.Sockets;

namespace Moltaro.Lattice.Replication;

// Every receive and send of a connection (FrameConnection) and the connect of a child (MasterConnector) pass here once they
// have begun. .NET looks at the token before it begins an operation of a socket and when a later end is taken, but not when
// the operation ends as it begins: a cancellation in between comes out as an abort of the system, on Windows above all
// (AwaitableSocketAsyncEventArgs). Here it is a cancellation; an abort that no token asked for stays a failure, and a
// connection asks once more for a receive that ended so (FrameConnection.IsFirstAbort).
internal static class SocketAbort
{
    public static ValueTask<int> AsCancellation(ValueTask<int> operation, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested || !operation.IsFaulted)
        {
            return operation;
        }

        var ended = operation.AsTask();

        return IsAborted(ended) ? ValueTask.FromCanceled<int>(cancellationToken) : new ValueTask<int>(ended);
    }

    public static ValueTask AsCancellation(ValueTask operation, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested || !operation.IsFaulted)
        {
            return operation;
        }

        var ended = operation.AsTask();

        return IsAborted(ended) ? ValueTask.FromCanceled(cancellationToken) : new ValueTask(ended);
    }

    private static bool IsAborted(Task operation) =>
        operation.Exception?.InnerException is SocketException { SocketErrorCode: SocketError.OperationAborted };
}
