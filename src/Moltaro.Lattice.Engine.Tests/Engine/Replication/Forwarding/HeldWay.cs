using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// The way from a child to its master through a LoopbackLink, which a test fills up under the child, on Windows, so that the
// next send of the child waits. What the child sends from then on is kept until the test lets it through, to the end of the
// child's connection and without the filling.
internal sealed class HeldWay : IDisposable
{
    private const byte Filling = 0xA5;

    private readonly MemoryStream _kept = new();

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile bool _held;

    private volatile bool _parked;

    private int _filled;

    public async Task CopyAsync(Socket from, Socket to, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];

        while (true)
        {
            if (_held)
            {
                _parked = true;
                await _released.Task.WaitAsync(cancellationToken);
            }

            var read = await from.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

            if (read == 0)
            {
                await LoopbackLink.SendAsync(to, WithoutTheFilling(), cancellationToken);

                return;
            }

            if (_held)
            {
                _kept.Write(buffer, 0, read);
            }
            else
            {
                await LoopbackLink.SendAsync(to, buffer.AsMemory(0, read), cancellationToken);
            }
        }
    }

    // On the thread of the child that is about to send: nothing else sends on its socket meanwhile.
    public void Fill(Socket socket)
    {
        _held = true;
        FillUp(socket);
        Assert.True(SpinWait.SpinUntil(() => _parked, Bound), "The link still reads what the child sends.");
        FillUp(socket);
    }

    public void Release() => _released.TrySetResult();

    public void Dispose()
    {
        Release();
        _kept.Dispose();
    }

    private byte[] WithoutTheFilling()
    {
        var kept = _kept.ToArray();
        var start = kept.AsSpan().IndexOf(Enumerable.Repeat(Filling, 1024).ToArray());

        return start < 0 ? kept : [.. kept[..start], .. kept[(start + _filled)..]];
    }

    // Windows takes a send whole while it holds less than its send buffer: parts far larger than the buffers of both sides
    // leave no room behind them.
    private void FillUp(Socket socket)
    {
        var part = new byte[1024 * 1024];
        Array.Fill(part, Filling);
        socket.Blocking = false;

        SocketError error;
        do
        {
            _filled += socket.Send(part, 0, part.Length, SocketFlags.None, out error);
        }
        while (error == SocketError.Success);

        Assert.Equal(SocketError.WouldBlock, error);
        socket.Blocking = true;
    }
}
