using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// The socket sends of a child (EngineTestInputs.ChildSocketSend), seen frame by frame: the time left in the head
// of each request as it leaves, a change of the payload of the first frame of the next request, and a hold of
// that frame before it is sent. A send that is not whole frames passes as it is.
internal sealed class ChildSends : IDisposable
{
    private readonly Lock _lock = new();

    private readonly HashSet<ulong> _requests = [];

    private readonly ConcurrentQueue<long> _heads = new();

    private Func<byte[], byte[]>? _change;

    private HeldEngineCallback? _hold;

    private int _frames;

    // The ticks of the time left in the head of each request, in the order they left.
    public IReadOnlyCollection<long> Heads => _heads;

    // The frames of requests sent or held.
    public int Frames => Volatile.Read(ref _frames);

    // The requests whose first frame was sent or is held.
    public int Requests
    {
        get
        {
            lock (_lock)
            {
                return _requests.Count;
            }
        }
    }

    // The payload of the first frame of a request: its announced length, then its body.
    public static byte[] WithTimeLeft(byte[] payload, long ticks)
    {
        var changed = payload.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(changed.AsSpan(sizeof(ulong) + ForwardPayload.OperationIdLength), ticks);
        return changed;
    }

    // The payload of a request of one frame cut to the body length given, which it announces.
    public static byte[] Cut(byte[] payload, int bodyLength)
    {
        var changed = new byte[sizeof(ulong) + bodyLength];
        BinaryPrimitives.WriteUInt64LittleEndian(changed, (ulong)bodyLength);
        payload.AsSpan(sizeof(ulong), bodyLength).CopyTo(changed.AsSpan(sizeof(ulong)));
        return changed;
    }

    public void ChangeNext(Func<byte[], byte[]> change) => Volatile.Write(ref _change, change);

    public HeldEngineCallback HoldNext()
    {
        var held = new HeldEngineCallback();
        Volatile.Write(ref _hold, held);
        return held;
    }

    public void Dispose() => Volatile.Read(ref _hold)?.Release();

    public async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var frames = WireFrame.TakeAll(bytes.Span);
        if (frames.Sum(frame => frame.Bytes.Length) != bytes.Length)
        {
            await LoopbackLink.SendAsync(socket, bytes, token);
            return bytes.Length;
        }

        var sent = new List<byte>(bytes.Length);
        HeldEngineCallback? hold = null;
        foreach (var frame in frames)
        {
            var changed = frame;
            if (frame.Kind == FrameKindEnum.WriteRequest)
            {
                Interlocked.Increment(ref _frames);
            }

            if (frame.Kind == FrameKindEnum.WriteRequest && Begins(frame.CorrelationId))
            {
                _heads.Enqueue(BinaryPrimitives.ReadInt64LittleEndian(frame.Payload.AsSpan(sizeof(ulong) + ForwardPayload.OperationIdLength)));
                if (Interlocked.Exchange(ref _change, null) is { } change)
                {
                    changed = frame.WithPayload(change(frame.Payload));
                }

                hold ??= Interlocked.Exchange(ref _hold, null);
            }

            sent.AddRange(changed.Bytes);
        }

        if (hold is not null)
        {
            await hold.HoldAsync().WaitAsync(token);
        }

        await LoopbackLink.SendAsync(socket, sent.ToArray(), token);
        return bytes.Length;
    }

    private bool Begins(ulong correlationId)
    {
        lock (_lock)
        {
            return _requests.Add(correlationId);
        }
    }
}
