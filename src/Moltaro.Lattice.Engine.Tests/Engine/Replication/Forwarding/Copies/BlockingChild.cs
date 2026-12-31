using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// A child made by hand that sends and receives on the thread of the test and blocks it meanwhile, so that a test can
// subtract what this thread allocates from what the process does. Every wait ends by the bound of the tests.
internal sealed class BlockingChild : IDisposable
{
    private readonly Socket _socket;

    private readonly byte[] _received = new byte[2 * Protocol.MaxFrame];

    private int _start;

    private int _end;

    private BlockingChild(Socket socket)
    {
        _socket = socket;
        _socket.NoDelay = true;
        _socket.ReceiveTimeout = (int)Bound.TotalMilliseconds;
        _socket.SendTimeout = (int)Bound.TotalMilliseconds;
    }

    public static async Task<BlockingChild> ConnectAsync(Uri master, WireFrame hello)
    {
        var child = new BlockingChild(await SystemPort.ConnectAsync(new IPEndPoint(IPAddress.Parse(master.Host), master.Port)).WaitAsync(Bound));
        child.Send(hello.Bytes);
        return child;
    }

    public void Send(byte[] frames) => Assert.Equal(frames.Length, _socket.Send(frames));

    // The payload of the next frame of the kind, until the next receive; the frames before it are dropped.
    public ReadOnlySpan<byte> Receive(FrameKindEnum kind)
    {
        // The timeout of the socket begins again with each heartbeat of a master that never answers.
        var began = Stopwatch.GetTimestamp();

        while (true)
        {
            Assert.True(Stopwatch.GetElapsedTime(began) < Bound, "The master did not send the frame the test waits for.");
            Fill(WireFrame.HeaderSize);
            var frame = WireFrame.HeaderSize + BinaryPrimitives.ReadInt32LittleEndian(_received.AsSpan(_start + 12));
            Fill(frame);

            var bytes = _received.AsSpan(_start, frame);
            _start += frame;
            if ((FrameKindEnum)BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == kind)
            {
                return bytes[WireFrame.HeaderSize..^Protocol.CheckSize];
            }
        }
    }

    public void Dispose() => _socket.Dispose();

    // Receives until the buffer holds the bytes from the start of the next frame.
    private void Fill(int bytes)
    {
        if (_start + bytes > _received.Length)
        {
            _received.AsSpan(_start, _end - _start).CopyTo(_received);
            _end -= _start;
            _start = 0;
        }

        while (_end - _start < bytes)
        {
            var read = _socket.Receive(_received.AsSpan(_end));
            if (read == 0)
            {
                Assert.Fail("The master ended the connection.");
            }

            _end += read;
        }
    }
}
