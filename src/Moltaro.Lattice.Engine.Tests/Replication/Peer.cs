using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication;

// A peer of the tests that connects to a master over loopback TCP itself and speaks the frames of the
// transport (WireFrame): it sends what the test gives, and reads what the master sends, up to a frame the
// test waits for or until the master ends the connection. As a hand-made child it acknowledges what the
// test says (SendAppliedAsync), each frame the next of its stream after those it sent. Every wait is
// bounded. Its receive buffer is fixed before it connects (LoopbackLink.ReceiveBuffer), so that while it
// reads nothing the master can hand its socket only that buffer and its own send buffer, and the master
// is still sending a load or a transaction of 8 MiB: on Windows the two take about 192 KiB, as measured;
// on Linux the send buffer may grow to 4 MiB, half of such a write (LoopbackLink.ReceiveBuffer). A test
// may leave the buffer to the system instead (ReplyNodes.PeerReceiveBuffer).
internal sealed class Peer : IDisposable
{
    private readonly Socket _socket;

    // What was received and not handed out yet, and the frames sent so far.
    private readonly List<byte> _received = [];

    private ulong _sent;

    private Peer(int? receiveBuffer)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (receiveBuffer is { } bytes)
        {
            _socket.ReceiveBufferSize = bytes;
        }

        ReceiveBufferSet = receiveBuffer;
    }

    // The receive buffer fixed before the socket connected; null when it is left to the system.
    public int? ReceiveBufferSet { get; }

    // The receive buffer the system gives the socket, read back from it: Linux reports twice the size fixed, and
    // grows a buffer left to it.
    public int ReceiveBufferSize => _socket.ReceiveBufferSize;

    // What has arrived and was not received yet.
    public int Unread => _socket.Available;

    public static async Task<Peer> ConnectAsync(Uri masterUri, int? receiveBuffer = LoopbackLink.ReceiveBuffer)
    {
        var peer = new Peer(receiveBuffer);

        await SystemPort.AskAsync(() => peer._socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(masterUri.Host), masterUri.Port))).WaitAsync(Bound);
        return peer;
    }

    public async Task SendAsync(WireFrame frame)
    {
        await SendBytesAsync(frame.Bytes);
        _sent++;
    }

    // The stream sequence the next frame this peer sends has to carry.
    public ulong NextStreamSequence => _sent + 1;

    // Sends an Applied of the sequence (TransactionPayload), as the next frame of the stream of this peer.
    public Task SendAppliedAsync(ulong applied) => SendAsync(AppliedFrame(applied, _sent + 1));

    // Sends an Applied of each sequence, in their order, in one buffer, so that they reach the master together.
    public async Task SendAppliedTogetherAsync(params ulong[] sequences)
    {
        var bytes = new List<byte>();

        foreach (var applied in sequences)
        {
            bytes.AddRange(AppliedFrame(applied, _sent + 1).Bytes);
            _sent++;
        }

        await SendBytesAsync(bytes.ToArray());
    }

    // The frame of an Applied of the sequence, with the stream sequence given, for a test that sends it among other
    // frames (SendBytesAsync).
    public static WireFrame AppliedFrame(ulong applied, ulong streamSequence)
    {
        var payload = new byte[sizeof(ulong)];

        BinaryPrimitives.WriteUInt64LittleEndian(payload, applied);

        return WireFrame.Make(FrameKindEnum.Applied, flags: 0, correlationId: 0, streamSequence, payload);
    }

    // Sends the bytes as they are, in one send: frames of the stream of this peer, numbered by the test from
    // NextStreamSequence and cut anywhere, whose bytes complete the number of frames given.
    public async Task SendBytesAsync(ReadOnlyMemory<byte> bytes, int completedFrames)
    {
        await SendBytesAsync(bytes);
        _sent += (ulong)completedFrames;
    }

    private async Task SendBytesAsync(ReadOnlyMemory<byte> bytes)
    {
        var unsent = bytes;

        while (!unsent.IsEmpty)
        {
            var sent = await _socket.SendAsync(unsent, SocketFlags.None).AsTask().WaitAsync(Bound);

            unsent = unsent[sent..];
        }
    }

    // Every whole frame the master sent since the last receive, up to and with the first one the
    // condition holds for, within the bound. A master that ends the connection before fails the test.
    public async Task<IReadOnlyList<WireFrame>> ReceiveUntilAsync(Func<WireFrame, bool> last)
    {
        var frames = new List<WireFrame>();
        var buffer = new byte[64 * 1024];
        var began = Stopwatch.GetTimestamp();

        while (true)
        {
            if (TakeFrames(frames, last))
            {
                return frames;
            }

            var read = await ReceiveAsync(buffer, began);

            Assert.True(read > 0, "The master ended the connection before the frame the test waits for.");
            _received.AddRange(buffer.AsSpan(0, read));
        }
    }

    // Every whole frame the master sent since the last receive, up to and with the first one the
    // condition holds for, or up to the end of the connection, closed or reset, within the bound; Ended
    // says which of the two came.
    public async Task<(IReadOnlyList<WireFrame> Frames, bool Ended)> ReceiveUntilOrTheEndAsync(Func<WireFrame, bool> last)
    {
        var frames = new List<WireFrame>();
        var buffer = new byte[64 * 1024];
        var began = Stopwatch.GetTimestamp();

        while (true)
        {
            if (TakeFrames(frames, last))
            {
                return (frames, false);
            }

            int read;

            try
            {
                read = await ReceiveAsync(buffer, began);
            }
            catch (SocketException exception) when (IsReset(exception))
            {
                return (frames, true);
            }

            if (read == 0)
            {
                return (frames, true);
            }

            _received.AddRange(buffer.AsSpan(0, read));
        }
    }

    // Every whole frame the master sent since the last receive until it ended the connection, within the
    // bound, and whether it ended its side in order (the end of the stream) rather than by a reset; a part
    // of a frame at the end is left out.
    public async Task<(IReadOnlyList<WireFrame> Frames, bool InOrder)> ReceiveToTheEndAsync()
    {
        var received = new List<byte>(_received);
        var buffer = new byte[64 * 1024];
        var began = Stopwatch.GetTimestamp();

        _received.Clear();

        try
        {
            while (true)
            {
                var read = await ReceiveAsync(buffer, began);

                if (read == 0)
                {
                    return (WireFrame.TakeAll([.. received]), true);
                }

                received.AddRange(buffer.AsSpan(0, read));
            }
        }
        catch (SocketException exception) when (IsReset(exception))
        {
            return (WireFrame.TakeAll([.. received]), false);
        }
    }

    // Reads what the master sends until it ends the connection, within the bound: true when it ended its
    // side in order, which the peer reads as the end of the stream, false when it reset the connection.
    public async Task<bool> EndedInOrderAsync()
    {
        var buffer = new byte[64 * 1024];
        var began = Stopwatch.GetTimestamp();

        try
        {
            while (await ReceiveAsync(buffer, began) > 0)
            {
            }

            return true;
        }
        catch (SocketException exception) when (IsReset(exception))
        {
            return false;
        }
    }

    // Every whole frame the master sent since the last receive until it ended the connection, closed or
    // reset, within the bound; a part of a frame at the end is left out.
    public async Task<IReadOnlyList<WireFrame>> ReceiveUntilTheEndAsync()
    {
        var received = new List<byte>(_received);
        var buffer = new byte[64 * 1024];
        var began = Stopwatch.GetTimestamp();

        _received.Clear();

        try
        {
            while (true)
            {
                var read = await ReceiveAsync(buffer, began);

                if (read == 0)
                {
                    break;
                }

                received.AddRange(buffer.AsSpan(0, read));
            }
        }
        catch (SocketException exception) when (IsReset(exception))
        {
            // A reset ends the connection as well.
        }

        return WireFrame.TakeAll([.. received]);
    }

    // Ends the connection with a reset, as the network does when the process of a peer is gone. Dispose
    // ends it in order.
    public void Reset()
    {
        // A linger of zero makes the close a reset.
        _socket.LingerState = new LingerOption(true, 0);
        _socket.Dispose();
    }

    // Ends the connection as a child that closes does: the end of its stream arrives in order, also while bytes of the
    // master lie unread.
    public void EndInOrder()
    {
        _socket.Shutdown(SocketShutdown.Send);
        _socket.Dispose();
    }

    public void Dispose() => _socket.Dispose();

    // Whether the failure is the reset of the master, which Windows reports as an abort to a peer whose own send met it.
    private static bool IsReset(SocketException exception) =>
        exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted;

    // One read of a wait that began at the instant given. The bound is for the whole wait: a master that goes on sending
    // heartbeats would keep a wait whose reads are bounded one by one from ever ending.
    private async Task<int> ReceiveAsync(byte[] buffer, long began)
    {
        var left = Bound - Stopwatch.GetElapsedTime(began);

        if (left <= TimeSpan.Zero)
        {
            throw new TimeoutException($"The master went on sending, but not what the test waits for, within {Bound}.");
        }

        return await _socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).AsTask().WaitAsync(left);
    }

    // Moves the whole frames received into frames, up to and with the first one the condition holds for, and says
    // whether that one came. One pass over what was received, however many frames it holds.
    private bool TakeFrames(List<WireFrame> frames, Func<WireFrame, bool> last)
    {
        var received = CollectionsMarshal.AsSpan(_received);
        var taken = 0;
        var found = false;

        while (!found && WireFrame.TryTake(received[taken..], out var frame))
        {
            taken += frame.Bytes.Length;
            frames.Add(frame);
            found = last(frame);
        }

        _received.RemoveRange(0, taken);
        return found;
    }
}
