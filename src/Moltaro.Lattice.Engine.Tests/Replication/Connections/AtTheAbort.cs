using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// Acts once, as an operation that the test begins after it has made this throws the abort of the system: on the thread of the
// throw, before any filter of the connection has looked at the exception.
internal sealed class AtTheAbort : IDisposable
{
    // Flows into what the test begins, and into nothing of the tests that run beside it.
    private readonly AsyncLocal<bool> _begunHere = new() { Value = true };

    private Action? _act;

    public AtTheAbort(Action act)
    {
        _act = act;
        AppDomain.CurrentDomain.FirstChanceException += Act;
    }

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= Act;

    private void Act(object? sender, FirstChanceExceptionEventArgs thrown)
    {
        if (_begunHere.Value && thrown.Exception is SocketException { SocketErrorCode: SocketError.OperationAborted })
        {
            Interlocked.Exchange(ref _act, null)?.Invoke();
        }
    }
}
