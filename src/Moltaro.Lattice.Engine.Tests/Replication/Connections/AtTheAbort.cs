using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// Sees whenever an operation of a socket throws the abort of the system, on the thread of the throw and before any filter of
// the connection has looked at the exception, and acts there. It sees what the test begins after it has made this and the
// loops it is told to follow, but nothing of the tests that run beside it. The lock guards the count of the aborts and is
// held while the system is asked for one: a receive is asked for once more only when the call that aborted it has returned.
internal sealed class AtTheAbort : IDisposable
{
    // How long an abort may be on its way before the system is asked again.
    private static readonly TimeSpan OnItsWay = TimeSpan.FromMilliseconds(100);

    private readonly AsyncLocal<bool> _follows = new() { Value = true };

    private readonly Lock _asking = new();

    private readonly Action? _act;

    private long _aborts;

    public AtTheAbort(Action? act = null)
    {
        _act = act;
        AppDomain.CurrentDomain.FirstChanceException += Act;
    }

    // For a hook on a loop of an instance, which runs without the context of whoever opened the instance
    // (Engine.Lifecycle.InstanceWorker): what that loop does and begins from here on is seen too.
    public void Follow() => _follows.Value = true;

    // Aborts what waits on the socket, or will wait there, once, and completes when that has thrown the abort. What waits has
    // to be followed. Whether the system found something does not tell: that can be an operation that has completed and is
    // not gone yet. An operation given that ends without the abort fails the test.
    public Task OnceAsync(Socket socket, Task? operation = null)
    {
        long before;
        lock (_asking)
        {
            before = _aborts;
        }

        Stopwatch? found = null;
        return Eventually.HoldsAsync(() =>
        {
            lock (_asking)
            {
                if (_aborts > before)
                {
                    return true;
                }

                Assert.False(operation is { IsCompleted: true }, $"The operation ended without the abort, with {operation?.Exception?.InnerException}");

                if (found is null || found.Elapsed > OnItsWay)
                {
                    found = SystemAbort.Of(socket) ? Stopwatch.StartNew() : null;
                }

                return false;
            }
        }, "Nothing that waited on the socket ended with the abort.");
    }

    // Asks the system once, whatever it finds: for an abort in the moment of something else.
    public bool Ask(Socket socket)
    {
        lock (_asking)
        {
            return SystemAbort.Of(socket);
        }
    }

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= Act;

    private void Act(object? sender, FirstChanceExceptionEventArgs thrown)
    {
        if (_follows.Value && thrown.Exception is SocketException { SocketErrorCode: SocketError.OperationAborted })
        {
            lock (_asking)
            {
                _aborts++;
            }

            _act?.Invoke();
        }
    }
}
