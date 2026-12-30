using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// What a Hello meets that comes near its deadline, by default 10 s after the master began to wait for it on its clock of
// delivery (docs/design/milestone-1-engine-contract.md, "A connection on the master"). The deadline is for the whole
// Hello, and the bytes that have arrived when it comes are read before the master decides. The Hello is one a real child
// sent (Handshake).
public sealed class HelloDeadlineTests
{
    private const string NoDeadline = "The wait for the Hello has no deadline on the clock of delivery a third of the SlowPeerTimeout after it began.";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // The reply to the Hello is held until the clock has passed the deadline, so that it passes during the handshake.
    [Fact]
    public async Task A_Hello_sent_a_tick_before_its_deadline_is_accepted_and_its_child_loads_although_the_deadline_then_passes()
    {
        var waits = new HelloWaits();
        using var reply = new HeldMasterSend(FrameKindEnum.HelloReply, beforeFirstFrame: () => { });
        await using var master = await OpenAsync(waits, beforeSend: reply.WaitAsync);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var peer = await waits.ConnectAsync(master);

        waits.Time.Advance(Deadline - Tick);
        Assert.Equal(0, waits.Time.DeliverDueTimers());
        await peer.SendAsync(handshake.Hello);
        await reply.EnteredAsync();
        waits.Time.Advance(Deadline);
        Assert.Equal(0, waits.Time.DeliverDueTimers());
        reply.Dispose();

        await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
    }

    [Fact]
    public async Task A_Hello_that_comes_in_parts_is_ended_at_the_deadline_of_its_first_wait_and_not_later_for_a_part()
    {
        var waits = new HelloWaits();
        await using var master = await OpenAsync(waits);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var peer = await waits.ConnectAsync(master);
        Assert.True(waits.Time.HasTimerDueIn(Deadline), NoDeadline);

        waits.Time.Advance(Deadline / 2);
        await waits.SendPartAsync(peer, handshake.Hello.Bytes.AsMemory(..^1));
        waits.Time.Advance(Deadline / 2 - Tick);
        Assert.Equal(0, waits.Time.DeliverDueTimers());

        waits.Time.Advance(Tick);
        Assert.Equal(1, waits.Time.DeliverDueTimers());
        Assert.Empty(await waits.EndAsync(peer));
    }

    // The bytes reach the socket of the master once the deadline has ended the receive and before the master decides. A
    // part of the Hello is read as well, and gives the rest no more time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bytes_that_wait_in_the_system_at_the_deadline_are_read_first_and_only_a_whole_Hello_among_them_is_accepted(bool whole)
    {
        var waits = new HelloWaits();
        Func<Socket, Task>? atDecision = null;
        await using var master = await OpenAsync(waits, beforeDecision: async socket =>
        {
            if (Interlocked.Exchange(ref atDecision, null) is { } arrive)
            {
                await arrive(socket);
            }
        });
        var handshake = await Handshake.RecordSettledAsync(master);
        using var peer = await waits.ConnectAsync(master);
        Assert.True(waits.Time.HasTimerDueIn(Deadline), NoDeadline);
        var bytes = whole ? handshake.Hello.Bytes : handshake.Hello.Bytes[..^1];
        Volatile.Write(ref atDecision, async socket =>
        {
            await peer.SendBytesAsync(bytes, completedFrames: whole ? 1 : 0);
            await Eventually.HoldsAsync(() => socket.Available >= bytes.Length, "The bytes are not waiting in the socket of the master.");
        });

        waits.Time.Advance(Deadline);
        Assert.Equal(1, waits.Time.DeliverDueTimers());

        if (whole)
        {
            await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        }
        else
        {
            Assert.Empty(await waits.EndAsync(peer));
        }

        Assert.Null(Volatile.Read(ref atDecision));
    }

    private static Task<EngineDatabase> OpenAsync(HelloWaits waits, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? beforeSend = null,
        Func<Socket, ValueTask>? beforeDecision = null) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = ReplicationNodes.BeyondTheBound,
        }, new EngineTestInputs
        {
            DeliveryTime = waits.Time,
            BeforeHelloRead = waits.ObserveRead,
            BeforeHelloDecision = beforeDecision,
            BeforeMasterSend = beforeSend,
        });
}
