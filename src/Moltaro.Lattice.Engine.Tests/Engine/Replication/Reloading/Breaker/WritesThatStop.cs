using System.Collections.Concurrent;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Stops the next write of a child at a place of its way to the sender until the test lets it go on. Every other write passes.
internal sealed class WritesThatStop
{
    private readonly ConcurrentDictionary<WriteStopEnum, HeldEngineCallback> _next = [];

    private readonly ConcurrentBag<HeldEngineCallback> _all = [];

    public HeldEngineCallback Next(WriteStopEnum stop)
    {
        var held = new HeldEngineCallback();
        _all.Add(held);
        Assert.True(_next.TryAdd(stop, held));
        return held;
    }

    public void Hold(WriteStopEnum stop)
    {
        if (_next.TryRemove(stop, out var held))
        {
            held.Hold();
        }
    }

    public void Release()
    {
        foreach (var held in _all)
        {
            held.Release();
        }
    }
}
