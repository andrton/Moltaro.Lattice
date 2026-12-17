using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Roots.Edits;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

// What the shared array pools do on their own while this listens (ArrayPoolEventSource): the arrays they let go of
// (BufferTrimmed), as a full collection makes them do with arrays idle for a while, and the arrays they allocate for a
// rent they have none to give (BufferAllocated, PoolExhausted), as for a thread whose slot is empty, and keep once
// returned: one array per thread, pool and size, so that a rent never returned still shows. Neither is what a measured
// operation holds or allocates for itself.
internal sealed class SharedPoolArrays : EventListener
{
    // ArrayPoolEventSource.BufferAllocatedReason.PoolExhausted; an array over the largest size a pool keeps is
    // allocated for each rent, with another reason.
    private const int PoolExhausted = 2;

    // The element type of each shared pool by the id the event names it by: those of the runtime and the runner, and
    // those the engine rents from.
    private static readonly Dictionary<int, Type> Elements = new()
    {
        [ArrayPool<byte>.Shared.GetHashCode()] = typeof(byte),
        [ArrayPool<char>.Shared.GetHashCode()] = typeof(char),
        [ArrayPool<object?>.Shared.GetHashCode()] = typeof(object),
        [ArrayPool<ulong>.Shared.GetHashCode()] = typeof(ulong),
        [ArrayPool<WireKey>.Shared.GetHashCode()] = typeof(WireKey),
        [ArrayPool<KeyValuePair<object?, object?>>.Shared.GetHashCode()] = typeof(KeyValuePair<object?, object?>),
        [ArrayPool<EditedEntry>.Shared.GetHashCode()] = typeof(EditedEntry),
    };

    private long _trimmed;

    private long _unsizedTrims;

    private long _restocked;

    private readonly ConcurrentDictionary<(long Thread, int Pool, int Size), bool> _restockedSlots = new();

    // The bytes of the arrays the pools let go of.
    public long Trimmed => Interlocked.Read(ref _trimmed);

    // The arrays let go of by a pool of another element type, which this cannot size.
    public long UnsizedTrims => Interlocked.Read(ref _unsizedTrims);

    // The bytes of the arrays the pools allocated to keep. Those of a pool of another element type are not counted.
    public long Restocked => Interlocked.Read(ref _restocked);

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName == "BufferTrimmed")
        {
            if (Bytes(eventData) is { } trimmed)
            {
                Interlocked.Add(ref _trimmed, trimmed);
            }
            else
            {
                Interlocked.Increment(ref _unsizedTrims);
            }
        }
        else if (eventData.EventName == "BufferAllocated"
            && Convert.ToInt32(Payload(eventData, "reason")) == PoolExhausted
            && Bytes(eventData) is { } restocked
            && _restockedSlots.TryAdd((eventData.OSThreadId, (int)Payload(eventData, "poolId"), (int)Payload(eventData, "bufferSize")), true))
        {
            Interlocked.Add(ref _restocked, restocked);
        }
    }

    private static long? Bytes(EventWrittenEventArgs eventData) =>
        Elements.TryGetValue((int)Payload(eventData, "poolId"), out var element)
            ? RuntimeLayout.ArrayBytes(element, (int)Payload(eventData, "bufferSize"))
            : null;

    private static object Payload(EventWrittenEventArgs eventData, string name) =>
        eventData.Payload![eventData.PayloadNames!.IndexOf(name)]!;
}
