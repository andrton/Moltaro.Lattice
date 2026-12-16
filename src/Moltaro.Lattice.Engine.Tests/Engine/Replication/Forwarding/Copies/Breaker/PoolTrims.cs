using System.Buffers;
using System.Diagnostics.Tracing;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// The bytes of the arrays ArrayPool<byte>.Shared lets go of while this listens (ArrayPoolEventSource, BufferTrimmed):
// at a full collection the pool drops an array that stayed idle about a minute, and the process then frees bytes
// that no node charged.
internal sealed class PoolTrims : EventListener
{
    private static readonly int SharedBytesPool = ArrayPool<byte>.Shared.GetHashCode();

    private long _bytes;

    public long Bytes => Interlocked.Read(ref _bytes);

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "BufferTrimmed" || (int)Payload(eventData, "poolId") != SharedBytesPool)
        {
            return;
        }

        Interlocked.Add(ref _bytes, RuntimeLayout.ArrayBytes(typeof(byte), (int)Payload(eventData, "bufferSize")));
    }

    private static object Payload(EventWrittenEventArgs eventData, string name) =>
        eventData.Payload![eventData.PayloadNames!.IndexOf(name)]!;
}
