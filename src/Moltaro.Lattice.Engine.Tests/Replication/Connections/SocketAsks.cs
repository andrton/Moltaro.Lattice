using System.Net.Sockets;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// Stands between a connection and its socket (EngineTestInputs.SocketReceive and ChildSocketSend). An ask that the test holds
// waits here, without the socket, until its token ends it or the test aborts it (HeldAsk); every other ask goes to the socket.
// So the test knows which ask it aborts, and no byte is lost with it. The lock protects the holds.
internal sealed class SocketAsks
{
    private readonly Lock _lock = new();

    private readonly List<(Func<bool>? When, TaskCompletionSource<HeldAsk> Held)> _holds = [];

    private int _count;

    // How many asks the connection has made.
    public int Count => Volatile.Read(ref _count);

    // Holds the next ask, or the next one at which the condition is true: it is read on the flow that asks, right before the
    // ask. Completes once that ask waits.
    public Task<HeldAsk> HoldNextAsync(Func<bool>? when = null)
    {
        var held = new TaskCompletionSource<HeldAsk>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            _holds.Add((when, held));
        }

        return held.Task;
    }

    public ValueTask<int> ReceiveAsync(Socket socket, Memory<byte> room, CancellationToken token) =>
        Hold(token) ?? socket.ReceiveAsync(room, SocketFlags.None, token);

    public ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token) =>
        Hold(token) ?? socket.SendAsync(bytes, SocketFlags.None, token);

    // For a send that goes to the socket after this (EngineTestInputs.BeforeMasterSend).
    public async ValueTask BeforeSendAsync(ReadOnlyMemory<byte> unsent, CancellationToken token)
    {
        if (Hold(token) is { } held)
        {
            await held;
        }
    }

    // The wait of the ask that begins now, or null when no hold is for it.
    private ValueTask<int>? Hold(CancellationToken token)
    {
        TaskCompletionSource<HeldAsk> held;

        lock (_lock)
        {
            Interlocked.Increment(ref _count);
            var index = _holds.FindIndex(hold => hold.When is null || hold.When());
            if (index < 0)
            {
                return null;
            }

            held = _holds[index].Held;
            _holds.RemoveAt(index);
        }

        var ask = new HeldAsk(token);
        held.SetResult(ask);

        return ask.EndAsync();
    }
}
