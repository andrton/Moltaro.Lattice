using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The abort of an operation that waits on the socket, asked for by no token (docs/design/milestone-1-engine-contract.md,
// "Waiting"). Windows can give it to a receive of a healthy connection, which is asked for once more; a second abort of the
// same receive ends the connection. A send is never repeated: a part of it may have left.
public sealed class AbortedOperationTests
{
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
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        var frames = FramesBeyondTheRoom(peer);
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(aborts, peer, receiving);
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
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        var frames = FramesBeyondTheRoom(peer);
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(aborts, peer, receiving);
        await peer.SendAsync(frames[..1]);
        await Eventually.HoldsAsync(() => receiving.IsCompleted || ConnectionProbe.Unread(peer.Connection) == 1, "The byte did not arrive.");
        await AbortAsync(aborts, peer, receiving);
        await peer.SendAsync(frames[1..]);

        Assert.Null(await Eventually.EndsAsync(receiving));
        await ExpectTheRestAsync(peer, operation, frames);
    }

    [Fact]
    public async Task Each_of_the_receives_of_a_connection_may_be_aborted_once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();

        for (var sequence = 1UL; sequence <= 3; sequence++)
        {
            var receiving = peer.Connection.ReceiveAsync(reading: null, CancellationToken.None).AsTask();
            await AbortAsync(aborts, peer, receiving);
            await peer.SendAsync(Frame(sequence));

            Assert.Null(await Eventually.EndsAsync(receiving));
            Assert.Equal(sequence, (await receiving).Header.StreamSequence);
        }
    }

    // As a master reads on after a wait: nothing came between the two aborts, but they are those of two receives.
    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_receive_after_one_that_was_aborted_and_then_cancelled_may_be_aborted_once_too(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        using var stop = new CancellationTokenSource();
        var asked = 0;
        await using var reading = new ReadProgress(new StillTime(), Silence, stop.Token, beforeRead: () => Interlocked.Increment(ref asked));
        var cancelled = peer.Connection.ReceiveAsync(reading, stop.Token).AsTask();
        await AbortAsync(aborts, peer, cancelled);
        await Eventually.HoldsAsync(() => cancelled.IsCompleted || Volatile.Read(ref asked) == 2, "The receive was not asked for once more.");
        await stop.CancelAsync();
        Assert.IsAssignableFrom<OperationCanceledException>(await Eventually.EndsAsync(cancelled));

        var frames = FramesBeyondTheRoom(peer);
        var receiving = peer.Begin(operation, CancellationToken.None);
        await AbortAsync(aborts, peer, receiving);
        await peer.SendAsync(frames);

        Assert.Null(await Eventually.EndsAsync(receiving));
        await ExpectTheRestAsync(peer, operation, frames);
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task Aborts_in_a_row_without_a_byte_between_them_end_a_receive_with_the_abort(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        var receiving = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(aborts, peer, receiving);
        await AbortAsync(aborts, peer, receiving);
        await AbortToItsEndAsync(peer, receiving);

        ExpectTheAbort(await Eventually.EndsAsync(receiving));
    }

    [Fact]
    public async Task A_receive_is_asked_for_once_more_and_not_twice()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var asked = 0;
        await using var reading = new ReadProgress(new StillTime(), Silence, CancellationToken.None, beforeRead: () => Interlocked.Increment(ref asked));
        var receiving = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();

        await AbortToItsEndAsync(peer, receiving);

        ExpectTheAbort(await Eventually.EndsAsync(receiving));
        Assert.Equal(2, asked);
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_receive_whose_token_ends_it_right_after_an_abort_is_cancelled(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var stop = new CancellationTokenSource();
        using var ends = new AtTheAbort(stop.Cancel);
        var receiving = peer.Begin(operation, stop.Token);

        await AbortAsync(ends, peer, receiving);

        Assert.IsAssignableFrom<OperationCanceledException>(await Eventually.EndsAsync(receiving));
    }

    // The timer of the reading ends a receive by a token of its own.
    [Fact]
    public async Task A_receive_whose_time_is_up_right_after_an_abort_says_that_the_peer_was_silent()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        var time = new ControlledTime();
        await using var reading = new ReadProgress(time, Silence, CancellationToken.None);
        using var passes = new AtTheAbort(() =>
        {
            time.Advance(Silence);
            time.DeliverDueTimers();
        });
        var receiving = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();

        await AbortAsync(passes, peer, receiving);
        await Eventually.HoldsAsync(() =>
        {
            time.DeliverDueTimers();

            return receiving.IsCompleted;
        }, "The receive waits on, though its time is up.");

        Assert.IsType<TimeoutException>(await Eventually.EndsAsync(receiving));
    }

    // The time of a message to be whole counts beside the silence, and neither starts again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_time_of_a_silent_peer_does_not_start_again_with_the_second_ask(bool wholeMessage)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        var time = new ControlledTime();
        var asked = 0;
        var left = wholeMessage ? Silence / 2 : Silence;
        await using var reading = new ReadProgress(time, Silence, CancellationToken.None, beforeRead: () => Interlocked.Increment(ref asked));
        reading.EndAfter(wholeMessage ? left : null);
        var receiving = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();
        time.Advance(left - Tick);

        await AbortAsync(aborts, peer, receiving);
        await Eventually.HoldsAsync(() => receiving.IsCompleted || Volatile.Read(ref asked) == 2, "The receive was not asked for once more.");
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(receiving.IsCompleted, $"The receive ended with {receiving.Exception?.InnerException} before its time was up.");

        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        Assert.IsType<TimeoutException>(await Eventually.EndsAsync(receiving));
    }

    // On every system the close of a socket aborts the receive that waits on it. Asked for once more, it finds the socket closed.
    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    public async Task A_receive_that_waits_while_its_own_side_closes_the_connection_ends_as_aborted_or_as_closed(ConnectionOperationEnum operation)
    {
        using var reset = await ConnectedPeer.ConnectAsync();
        using var ended = await ConnectedPeer.ConnectAsync();
        var receivingAtTheReset = reset.Begin(operation, CancellationToken.None);
        var receivingAtTheEnd = ended.Begin(operation, CancellationToken.None);

        reset.Connection.Reset();
        ended.Connection.Dispose();

        ExpectTheClose(await Eventually.EndsAsync(receivingAtTheReset));
        ExpectTheClose(await Eventually.EndsAsync(receivingAtTheEnd));

        static void ExpectTheClose(Exception? end) =>
            Assert.True(end is SocketException { SocketErrorCode: SocketError.OperationAborted } or ObjectDisposedException, $"The receive ended with {end}");
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.Send)]
    [InlineData(ConnectionOperationEnum.SendPart)]
    public async Task An_abort_that_no_token_asked_for_fails_a_send(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var aborts = new AtTheAbort();
        var sending = peer.Begin(operation, CancellationToken.None);

        await AbortAsync(aborts, peer, sending);

        ExpectTheAbort(await Eventually.EndsAsync(sending));
    }

    private static Task AbortAsync(AtTheAbort aborts, ConnectedPeer peer, Task operation) => aborts.OnceAsync(peer.Socket, operation);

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
