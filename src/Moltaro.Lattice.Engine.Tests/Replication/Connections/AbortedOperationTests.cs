using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The abort of an operation that waits on the socket, asked for by no token (docs/design/milestone-1-engine-contract.md,
// "Waiting"). Windows can give it to a receive of a healthy connection, which is asked for once more; a second one in a row
// ends the connection. A send is never repeated: a part of it may have left.
public sealed class AbortedOperationTests
{
    private const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    // The bytes of a frame without a payload.
    private const int FrameSize = WireFrame.HeaderSize + Protocol.CheckSize;

    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    // The shortest time a timer of the reading is armed for.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_receive_that_is_aborted_goes_on_and_every_frame_after_it_arrives_once_and_in_order(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var frames = FramesBeyondTheRoom(peer);
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(peer, receiving);
        await peer.SendAsync(frames);

        Assert.Null(await Eventually.EndsAsync(receiving));
        await ExpectTheRestAsync(peer, operation, frames);
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_byte_between_two_aborts_lets_a_receive_go_on(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var frames = FramesBeyondTheRoom(peer);
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(peer, receiving);
        await peer.SendAsync(frames[..1]);
        await Eventually.HoldsAsync(() => receiving.IsCompleted || ConnectionProbe.Unread(peer.Connection) == 1, "The byte did not arrive.");
        await AbortAsync(peer, receiving);
        await peer.SendAsync(frames[1..]);

        Assert.Null(await Eventually.EndsAsync(receiving));
        await ExpectTheRestAsync(peer, operation, frames);
    }

    // What the connection holds unread is the same at each abort, nothing: the frame between them is what counts.
    [Fact]
    public async Task Each_of_the_receives_of_a_connection_may_be_aborted_once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();

        for (var sequence = 1UL; sequence <= 3; sequence++)
        {
            var receiving = peer.Connection.ReceiveAsync(reading: null, CancellationToken.None).AsTask();
            await AbortAsync(peer, receiving);
            await peer.SendAsync(Frame(sequence));

            Assert.Null(await Eventually.EndsAsync(receiving));
            Assert.Equal(sequence, (await receiving).Header.StreamSequence);
        }
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task Aborts_in_a_row_without_a_byte_between_them_end_a_receive_with_the_abort(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(peer, receiving);
        await AbortAsync(peer, receiving);
        await AbortToItsEndAsync(peer, receiving);

        ExpectTheAbort(await Eventually.EndsAsync(receiving));
    }

    [Fact]
    public async Task A_receive_is_asked_for_once_more_and_not_twice()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var asked = 0;
        await using var reading = new ReadProgress(new StillTime(), Silence, CancellationToken.None, beforeRead: () => Interlocked.Increment(ref asked));
        var receiving = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();

        await AbortToItsEndAsync(peer, receiving);

        ExpectTheAbort(await Eventually.EndsAsync(receiving));
        Assert.Equal(2, asked);
    }

    // The time of a message to be whole counts beside the silence, and neither starts again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_time_of_a_silent_peer_does_not_start_again_with_the_second_ask(bool wholeMessage)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var time = new ControlledTime();
        var asked = 0;
        var left = wholeMessage ? Silence / 2 : Silence;
        await using var reading = new ReadProgress(time, Silence, CancellationToken.None, beforeRead: () => Interlocked.Increment(ref asked));
        reading.EndAfter(wholeMessage ? left : null);
        var receiving = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();
        time.Advance(left - Tick);

        await AbortAsync(peer, receiving);
        await Eventually.HoldsAsync(() => receiving.IsCompleted || Volatile.Read(ref asked) == 2, "The receive was not asked for once more.");
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(receiving.IsCompleted, $"The receive ended with {receiving.Exception?.InnerException} before its time was up.");

        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        Assert.IsType<TimeoutException>(await Eventually.EndsAsync(receiving));
    }

    // On every system the close of a socket aborts the receive that waits on it.
    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_receive_that_waits_while_its_own_side_closes_the_connection_ends_with_the_abort(ConnectionOperationEnum operation)
    {
        using var reset = await ConnectedPeer.ConnectAsync();
        using var ended = await ConnectedPeer.ConnectAsync();
        var receivingAtTheReset = reset.Begin(operation, CancellationToken.None);
        var receivingAtTheEnd = ended.Begin(operation, CancellationToken.None);

        reset.Connection.Reset();
        ended.Connection.Dispose();

        ExpectTheAbort(await Eventually.EndsAsync(receivingAtTheReset));
        ExpectTheAbort(await Eventually.EndsAsync(receivingAtTheEnd));
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.Send)]
    [InlineData(ConnectionOperationEnum.SendPart)]
    public async Task An_abort_that_no_token_asked_for_fails_a_send(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var sending = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(peer, sending);

        ExpectTheAbort(await Eventually.EndsAsync(sending));
    }

    // Aborts the operation once it waits on the socket.
    private static Task AbortAsync(ConnectedPeer peer, Task operation) =>
        Eventually.HoldsAsync(() =>
        {
            Assert.False(operation.IsCompleted, $"The operation did not wait: it has ended with {operation.Exception?.InnerException}");

            return SystemAbort.Of(peer.Socket);
        }, "The operation did not wait on the socket.");

    // Aborts the receive whenever it waits on the socket.
    private static Task AbortToItsEndAsync(ConnectedPeer peer, Task receiving) =>
        Eventually.HoldsAsync(() =>
        {
            SystemAbort.Of(peer.Socket);

            return receiving.IsCompleted;
        }, "The receive was asked for again and again.");

    private static void ExpectTheAbort(Exception? end) =>
        Assert.Equal(SocketError.OperationAborted, Assert.IsType<SocketException>(end).SocketErrorCode);

    // More frames than the room of the buffer holds, so that a receive ahead ends once it is full.
    private static byte[] FramesBeyondTheRoom(ConnectedPeer peer) =>
        [.. Enumerable.Range(1, (peer.Connection.ReceiveArray.Length / FrameSize) + 2).SelectMany(sequence => Frame((ulong)sequence))];

    private static byte[] Frame(ulong sequence) => WireFrame.Make(FrameKindEnum.Heartbeat, 0, 0, sequence, []).Bytes;

    // The frames that the operation did not take, each once and in the order they were sent.
    private static async Task ExpectTheRestAsync(ConnectedPeer peer, ConnectionOperationEnum operation, byte[] frames)
    {
        var next = operation is ConnectionOperationEnum.Receive or ConnectionOperationEnum.ReceiveWithReading ? 2 : 1;

        for (; next <= frames.Length / FrameSize; next++)
        {
            var frame = await peer.Connection.ReceiveAsync(reading: null, CancellationToken.None).AsTask().WaitAsync(Bound);
            Assert.Equal((ulong)next, frame.Header.StreamSequence);
        }
    }
}
