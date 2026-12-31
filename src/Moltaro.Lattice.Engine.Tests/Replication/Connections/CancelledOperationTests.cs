using System.Diagnostics;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// A cancellation that meets the begin of an operation of the socket comes out of .NET on Windows as the abort of the system
// (docs/design/milestone-1-engine-contract.md, "Waiting"): for the connection it is a cancellation like any other. A reset,
// and an abort that no token asked for, stay what they are.
public sealed class CancelledOperationTests
{
    private const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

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

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => Begin(peer, operation, token));
        using var connected = peer;

        Assert.IsAssignableFrom<OperationCanceledException>(end);
    }

    [Fact]
    public async Task A_receive_ahead_whose_token_ends_it_as_it_begins_goes_on_with_the_next_byte()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => Begin(peer, ConnectionOperationEnum.ReceiveAhead, token));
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

        var (peer, end) = await CancelledAsItBeginsAsync((peer, token) => Begin(peer, operation, token), before: async peer =>
        {
            await peer.ActAsync(PeerActEnum.Reset);
            await Eventually.HoldsAsync(() => peer.Socket.Poll(0, SelectMode.SelectRead), "The reset of the peer did not arrive.");
        });
        using var connected = peer;

        var failure = Assert.IsType<SocketException>(end);
        Assert.True(failure.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted, $"The operation failed with {failure.SocketErrorCode}.");
    }

    [Theory]
    [InlineData(ConnectionOperationEnum.ReceiveAhead)]
    [InlineData(ConnectionOperationEnum.WaitForPeer)]
    [InlineData(ConnectionOperationEnum.Receive)]
    [InlineData(ConnectionOperationEnum.ReceiveWithReading)]
    [InlineData(ConnectionOperationEnum.Send)]
    [InlineData(ConnectionOperationEnum.SendPart)]
    public async Task An_abort_that_no_token_asked_for_fails_the_operation(ConnectionOperationEnum operation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        using var peer = await ConnectedPeer.ConnectAsync();
        using var never = new CancellationTokenSource();
        var waiting = Begin(peer, operation, never.Token);

        Assert.True(SystemAbort.Of(peer.Socket), "The operation did not wait on the socket.");

        var failure = Assert.IsType<SocketException>(await Eventually.EndsAsync(waiting));
        Assert.Equal(SocketError.OperationAborted, failure.SocketErrorCode);
    }

    // Begins the operation on this thread, on a connection of its own, and cancels it as it begins. An end that comes in too
    // late for that is no case of these tests: the next connection then has its turn.
    private static async Task<(ConnectedPeer Peer, Exception? End)> CancelledAsItBeginsAsync(Func<ConnectedPeer, CancellationToken, Task> begin,
        Func<ConnectedPeer, Task>? before = null)
    {
        var waited = Stopwatch.StartNew();

        while (waited.Elapsed < Bound)
        {
            var peer = await ConnectedPeer.ConnectAsync();
            await (before?.Invoke(peer) ?? Task.CompletedTask);

            using var source = new CancellationTokenSource();
            Task operation;
            bool endedAtOnce;
            using (new CancelledBegin(source))
            {
                operation = begin(peer, source.Token);
                endedAtOnce = operation.IsCompleted;
            }

            var end = await Eventually.EndsAsync(operation);
            if (endedAtOnce)
            {
                Assert.True(source.IsCancellationRequested, "The operation ended without the event of .NET that cancels it as it begins.");

                return (peer, end);
            }

            peer.Dispose();
        }

        throw new TimeoutException($"No operation ended as it began within {Bound}.");
    }

    // A send waits: the peer reads nothing, and the system holds more for it than it takes.
    private static Task Begin(ConnectedPeer peer, ConnectionOperationEnum operation, CancellationToken token)
    {
        var connection = peer.Connection;
        if (operation is ConnectionOperationEnum.Send or ConnectionOperationEnum.SendPart)
        {
            FillTheWay(peer.Socket);
            connection.Add(FrameKindEnum.Heartbeat, 0, []);
        }

        return operation switch
        {
            ConnectionOperationEnum.ReceiveAhead => connection.ReceiveAheadAsync(token),
            ConnectionOperationEnum.WaitForPeer => connection.WaitForPeerAsync(token),
            ConnectionOperationEnum.Receive => connection.ReceiveAsync(reading: null, token).AsTask(),
            ConnectionOperationEnum.ReceiveWithReading => ReceiveWithReadingAsync(connection, token),
            ConnectionOperationEnum.Send => connection.SendAsync(token).AsTask(),
            _ => connection.SendPartAsync(connection.TakeOutgoing(), send: null, token).AsTask(),
        };
    }

    private static async Task ReceiveWithReadingAsync(FrameConnection connection, CancellationToken token)
    {
        await using var reading = new ReadProgress(new StillTime(), Silence, token);
        await connection.ReceiveAsync(reading, token);
    }

    // Windows takes a send whole while it holds less than its send buffer: a part far larger than the buffers of both sides
    // leaves no room behind it.
    private static void FillTheWay(Socket socket)
    {
        var part = new byte[1024 * 1024];
        socket.Blocking = false;

        SocketError error;
        do
        {
            socket.Send(part, 0, part.Length, SocketFlags.None, out error);
        }
        while (error == SocketError.Success);

        socket.Blocking = true;
    }
}
