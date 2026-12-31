using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// Acts whenever an operation of a socket throws the abort of the system, on the thread of the throw and before any filter of
// the connection has looked at the exception. It sees what the test begins after it has made this and the loops it is told
// to follow, but nothing of the tests that run beside it.
internal sealed class AtTheAbort : IDisposable
{
    private readonly AsyncLocal<bool> _follows = new() { Value = true };

    private readonly Action _act;

    public AtTheAbort(Action act)
    {
        _act = act;
        AppDomain.CurrentDomain.FirstChanceException += Act;
    }

    // For a hook on a loop of an instance, which runs without the context of whoever opened the instance
    // (Engine.Lifecycle.InstanceWorker): what that loop does and begins from here on is seen too.
    public void Follow() => _follows.Value = true;

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= Act;

    private void Act(object? sender, FirstChanceExceptionEventArgs thrown)
    {
        if (_follows.Value && thrown.Exception is SocketException { SocketErrorCode: SocketError.OperationAborted })
        {
            _act();
        }
    }
}
