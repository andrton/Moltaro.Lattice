using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// A cancellation that meets the begin of an operation of the socket comes out of .NET on Windows as the abort of the system
// (docs/design/milestone-1-engine-contract.md, "Waiting"): for the connection it is a cancellation like any other. A reset
// stays what it is, and an abort that no token asked for is another matter (AbortedOperationTests).
public sealed class CancelledOperationTests
{
    private const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    [InlineData(ConnectionOperationEnum.Send)]
    [InlineData(ConnectionOperationEnum.SendPart)]
    public async Task An_operation_whose_token_ends_it_as_it_begins_is_cancelled(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => peer.Begin(operation, token));
        using var connected = peer;

        Assert.IsAssignableFrom<OperationCanceledException>(end);
    }

    [Fact]
    public async Task A_receive_ahead_whose_token_ends_it_as_it_begins_goes_on_with_the_next_byte()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => peer.Begin(ConnectionOperationEnum.ReceiveAhead, token));
        using var connected = peer;
        Assert.IsAssignableFrom<OperationCanceledException>(end);

        var room = peer.Connection.ReceiveArray;
        byte[] bytes = [.. Enumerable.Range(1, room.Length).Select(index => (byte)index)];
        await peer.SendAsync(bytes);

        Assert.False(await peer.Connection.ReceiveAheadAsync(CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(bytes, room);
    }

    // The timer of the reading ends a receive by a token of its own, which the caller never sees.
    [Fact]
    public async Task A_receive_whose_time_is_up_as_it_begins_says_that_the_peer_was_silent()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        var (peer, end) = await CancelledAsItBeginsAsync(async (peer, moment) =>
        {
            var time = new ControlledTime();
            await using var reading = new ReadProgress(time, Silence, CancellationToken.None);
            await using var passes = moment.Register(() =>
            {
                time.Advance(Silence);
                time.DeliverDueTimers();
            });

            await peer.Connection.ReceiveAsync(reading, CancellationToken.None);
        });
        using var connected = peer;

        Assert.IsType<TimeoutException>(end);
    }

    // The timer of an earlier wait has decided and cancels only after the bytes of that wait have come, just as the next
    // receive begins.
    [Fact]
    public async Task A_late_timer_that_meets_the_begin_of_a_later_receive_lets_the_reader_read_on()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        ControlledTime time = null!;
        ReadProgress reading = null!;
        var readsHere = 0;
        var (peer, receiving) = await AtItsBeginAsync((peer, moment) =>
        {
            var thread = Environment.CurrentManagedThreadId;
            readsHere = 0;
            time = new ControlledTime();
            reading = new ReadProgress(time, Silence, CancellationToken.None, beforeRead: () => readsHere += Environment.CurrentManagedThreadId == thread ? 1 : 0);
            var timer = (CancellationTokenSource)typeof(ReadProgress).GetField("_receive", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(reading)!;
            moment.Register(timer.Cancel);

            return peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();
        }, hasMetIt: receiving => receiving.IsCompleted || readsHere == 2);
        using var connected = peer;
        await using var ended = reading;

        Assert.False(receiving.IsCompleted, $"The receive ended with {receiving.Exception?.InnerException}, though the time of its wait was not up.");
        await peer.SendAsync(WireFrame.Make(FrameKindEnum.Heartbeat, 0, 0, 1, []).Bytes);
        await receiving.WaitAsync(Bound);

        // The time of the next wait counts as ever.
        var next = peer.Connection.ReceiveAsync(reading, CancellationToken.None).AsTask();
        time.Advance(Silence - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(next.IsCompleted);
        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        Assert.IsType<TimeoutException>(await Eventually.EndsAsync(next));
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    [InlineData(ConnectionOperationEnum.Send)]
    [InlineData(ConnectionOperationEnum.SendPart)]
    public async Task An_operation_that_finds_the_connection_reset_fails_with_the_reset_although_its_token_ends_it_too(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => peer.Begin(operation, token), before: async peer =>
        {
            await peer.ActAsync(PeerActEnum.Reset);
            await Eventually.HoldsAsync(() => peer.Socket.Poll(0, SelectMode.SelectRead), "The reset of the peer did not arrive.");
        });
        using var connected = peer;

        var failure = Assert.IsType<SocketException>(end);
        Assert.True(failure.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted, $"The operation failed with {failure.SocketErrorCode}.");
    }

    private static async Task<(ConnectedPeer Peer, Exception? End)> CancelledAsItBeginsAsync(Func<ConnectedPeer, CancellationToken, Task> begin,
        Func<ConnectedPeer, Task>? before = null)
    {
        var (peer, operation) = await AtItsBeginAsync(begin, hasMetIt: static operation => operation.IsCompleted, before);

        return (peer, await Eventually.EndsAsync(operation));
    }

    // Begins the operation on this thread, on a connection of its own, and cancels it as it begins. An end that comes in too
    // late for that is no case of these tests: the next connection then has its turn.
    private static async Task<(ConnectedPeer Peer, Task Operation)> AtItsBeginAsync(Func<ConnectedPeer, CancellationToken, Task> begin,
        Func<Task, bool> hasMetIt, Func<ConnectedPeer, Task>? before = null)
    {
        var waited = Stopwatch.StartNew();

        while (waited.Elapsed < Bound)
        {
            var peer = await ConnectedPeer.ConnectAsync();
            await (before?.Invoke(peer) ?? Task.CompletedTask);

            using var source = new CancellationTokenSource();
            Task operation;
            bool metItsBegin;
            using (new CancelledBegin(source))
            {
                operation = begin(peer, source.Token);
                metItsBegin = hasMetIt(operation);
            }

            Assert.True(source.IsCancellationRequested, "The operation began without the event of .NET that cancels it as it begins.");
            if (metItsBegin)
            {
                return (peer, operation);
            }

            peer.Dispose();
            await Eventually.EndsAsync(operation);
        }

        throw new TimeoutException($"No operation met its cancellation as it began within {Bound}.");
    }
}
