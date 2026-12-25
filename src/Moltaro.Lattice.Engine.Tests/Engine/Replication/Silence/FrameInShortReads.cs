using System.Net.Sockets;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The relay withholds one frame. Send it through the last hop one byte
// at a time, waiting for each read so TCP cannot merge them. Advance
// only on the receiving thread, before it consumes that byte.
internal sealed class FrameInShortReads : IAsyncDisposable
{
    private readonly TaskCompletionSource<Socket> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _progress = new(0);
    private readonly LoopbackLink _link;
    private readonly ControlledTime _time;
    private readonly int _ticks;
    private int _length;
    private int _received;

    public FrameInShortReads(Uri address, ControlledTime time, int ticks)
    {
        _time = time;
        _ticks = ticks;
        _link = new LoopbackLink(address, (from, to, token) =>
        {
            to.NoDelay = true;
            _connected.SetResult(to);
            return LoopbackLink.CopyAsync(from, to, token);
        });
    }

    public Uri Address => _link.Address;

    public ValueTask ObserveAsync(CancellationToken cancellationToken)
    {
        var index = ++_received;
        if (index is 1 or 2)
        {
            _time.Advance(DefaultInterval);
        }
        else if (index == Volatile.Read(ref _length))
        {
            _time.Advance(DefaultTimeout - 2 * DefaultInterval + TimeSpan.FromTicks(_ticks));
        }

        _progress.Release();
        return ValueTask.CompletedTask;
    }

    public async Task SendAsync(byte[] bytes)
    {
        Volatile.Write(ref _length, bytes.Length);
        var socket = await _connected.Task.WaitAsync(Bound);
        using var deadline = new CancellationTokenSource(Bound);
        for (var index = 0; index < bytes.Length; index++)
        {
            await LoopbackLink.SendAsync(socket, bytes.AsMemory(index, 1), deadline.Token);
            await _progress.WaitAsync(deadline.Token);
        }

        Assert.Equal(bytes.Length, _received);
        Assert.Equal(DefaultTimeout.Ticks + _ticks, _time.GetTimestamp());
    }

    public ValueTask DisposeAsync()
    {
        _progress.Dispose();
        return _link.DisposeAsync();
    }
}
