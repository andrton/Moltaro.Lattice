using System.Net.Sockets;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// An ask of a connection that waits without the socket (SocketAsks), until its token ends it or the test aborts it.
internal sealed class HeldAsk
{
    private readonly TaskCompletionSource<int> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly CancellationTokenRegistration _cancellation;

    public HeldAsk(CancellationToken token) =>
        _cancellation = token.UnsafeRegister(static (end, ended) => ((TaskCompletionSource<int>)end!).TrySetCanceled(ended), _end);

    public ValueTask<int> EndAsync() => new(_end.Task);

    // Ends the ask with the abort of the system that Windows can give it though no token asked for one. What is given runs once
    // the token can end this ask no more, and before the connection sees the abort.
    public void Abort(Action? meanwhile = null)
    {
        _cancellation.Dispose();
        meanwhile?.Invoke();
        Assert.True(_end.TrySetException(new SocketException((int)SocketError.OperationAborted)), "The token had ended the ask before its abort.");
    }
}
