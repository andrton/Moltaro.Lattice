using System.Collections.Concurrent;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// A link between one child and its master (LoopbackLink) that passes what the master sends frame by frame and, once
// armed, stops the stream inside a frame of a transaction the test names: the first bytes of that frame go to the child
// in one send with the last bytes of the frame before it, so that the child receives them in the same read that
// completes that frame, and the rest waits until Release. While armed, the last bytes of each frame wait for the next.
internal sealed class StoppingLink : IAsyncDisposable
{
    // The bytes of each frame held back for the send of the next one while the link is armed.
    private const int Tail = 10;

    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly LoopbackLink _link;

    // The length of the effects each transaction the link passed announces.
    private readonly ConcurrentDictionary<ulong, ulong> _announced = new();

    private volatile bool _armed;

    // The place of the stop: the transaction, the index of its frame and the bytes of that frame sent before it.
    private ulong _sequence;

    private int _frame;

    private int _bytes;

    private StoppingLink(Uri masterUri)
    {
        _link = new LoopbackLink(masterUri, CopyToChildAsync);
    }

    public Uri Address => _link.Address;

    public static StoppingLink Start(Uri masterUri) => new(masterUri);

    // The length of the effects the transaction announces, once its first frame has passed the link, within the bound.
    public async Task<ulong> AnnouncedAsync(ulong sequence)
    {
        await Eventually.HoldsAsync(() => _announced.ContainsKey(sequence), $"The transaction {sequence} did not pass the link.");
        return _announced[sequence];
    }

    // From now on the link stops the stream at the frame of the transaction given, after the bytes given of it.
    public void Arm(ulong sequence, int frame, int bytes)
    {
        _sequence = sequence;
        _frame = frame;
        _bytes = bytes;
        _armed = true;
    }

    // Completes once the link has sent the bytes before the stop.
    public Task StoppedAsync() => _stopped.Task.WaitAsync(Bound);

    // The bytes of effects of the frames of the transaction of the stop that passed whole before it, once it is stopped.
    public long EffectsBeforeStop { get; private set; }

    // Passes the rest, and from then on everything as it comes.
    public void Release() => _released.TrySetResult();

    // Ends both connections with a reset. A reset on Linux leaves the child the bytes that reached it before, so a
    // test that cuts inside a transaction cuts once the link has stopped the stream there.
    public void Cut() => _link.Cut();

    public ValueTask DisposeAsync() => _link.DisposeAsync();

    private async Task CopyToChildAsync(Socket master, Socket child, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var pending = new List<byte>();
        byte[] tail = [];

        // The transaction the frames belong to, and the index of the frame in it.
        var sequence = 0UL;
        var index = -1;
        var inTransaction = false;

        while (true)
        {
            var read = await master.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

            if (read == 0)
            {
                await LoopbackLink.SendAsync(child, tail, cancellationToken);
                child.Shutdown(SocketShutdown.Send);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            pending.AddRange(buffer.AsSpan(0, read));

            while (WireFrame.TryTake([.. pending], out var frame))
            {
                pending.RemoveRange(0, frame.Bytes.Length);

                if (frame.Kind == FrameKindEnum.Transaction)
                {
                    if (!inTransaction)
                    {
                        sequence = TransactionPayload.SequenceOf(frame);
                        index = -1;
                        _announced[sequence] = TransactionPayload.AnnouncedLengthOf(frame);
                    }

                    index++;
                    inTransaction = !frame.EndsABody;
                    if (_armed && sequence == _sequence && index < _frame)
                    {
                        EffectsBeforeStop += frame.Payload.Length - (index == 0 ? TransactionPayload.HeaderSize : 0);
                    }
                }

                if (!_armed)
                {
                    await LoopbackLink.SendAsync(child, frame.Bytes, cancellationToken);
                }
                else if (frame.Kind == FrameKindEnum.Transaction && sequence == _sequence && index == _frame)
                {
                    _armed = false;
                    byte[] beforeStop = [.. tail, .. frame.Bytes.AsSpan(0, _bytes)];
                    await LoopbackLink.SendAsync(child, beforeStop, cancellationToken);
                    tail = [];
                    _stopped.TrySetResult();

                    await _released.Task.WaitAsync(cancellationToken);
                    await LoopbackLink.SendAsync(child, frame.Bytes.AsMemory(_bytes), cancellationToken);
                }
                else
                {
                    byte[] passed = [.. tail, .. frame.Bytes.AsSpan(0, frame.Bytes.Length - Tail)];
                    await LoopbackLink.SendAsync(child, passed, cancellationToken);
                    tail = frame.Bytes[^Tail..];
                }
            }
        }
    }
}
