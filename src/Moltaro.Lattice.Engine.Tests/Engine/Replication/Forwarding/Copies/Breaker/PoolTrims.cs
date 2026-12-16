using System.Buffers;
using System.Diagnostics.Tracing;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Roots.Edits;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// The bytes of the arrays the shared array pools let go of while this listens (ArrayPoolEventSource, BufferTrimmed):
// at a full collection every shared pool drops the arrays that stayed idle about a minute, the pool of chars of the
// runtime and the runner among them, and the process then frees bytes that no node charged.
internal sealed class PoolTrims : EventListener
{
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

    private long _bytes;

    private long _unsized;

    public long Bytes => Interlocked.Read(ref _bytes);

    // The arrays let go of by a pool of another element type, which this cannot size.
    public long Unsized => Interlocked.Read(ref _unsized);

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "BufferTrimmed")
        {
            return;
        }

        if (!Elements.TryGetValue((int)Payload(eventData, "poolId"), out var element))
        {
            Interlocked.Increment(ref _unsized);
            return;
        }

        Interlocked.Add(ref _bytes, RuntimeLayout.ArrayBytes(element, (int)Payload(eventData, "bufferSize")));
    }

    private static object Payload(EventWrittenEventArgs eventData, string name) =>
        eventData.Payload![eventData.PayloadNames!.IndexOf(name)]!;
}
