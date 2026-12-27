using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// The wait of a load, and of the catch-up after it, for what the master sends next (the documentation of
// LatticeDatabaseOptions.OpenTimeout) counts on the child's clock of delivery only while the child waits for bytes,
// and each byte read starts it again. The test sends the load itself (HeldFrames) and moves that clock while the child
// waits; nothing else of the child runs on it before it is ready. The master's clocks of silence and delivery do not
// move, so it sends no heartbeat and never gives up on the child.
public sealed class LoadDeadlineTests
{
    private static readonly TimeSpan DefaultOpenTimeout = new LatticeDatabaseOptions().OpenTimeout;

    [Theory]
    [InlineData("silence")]
    [InlineData("partial frame")]
    public async Task A_load_waiting_for_its_next_byte_ends_one_OpenTimeout_after_its_last_byte_and_not_a_tick_before(string stall)
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync();
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var load = HeldFrames.Start(master.ListenUri!, PassesTheHandshake);
        var child = OpenChild(load, time, DefaultOpenTimeout, out var opening);
        await using var closing = child;
        var bytes = await LoadAsync(load);
        await load.WaitingAsync();

        var sinceLastByte = TimeSpan.Zero;
        if (stall == "partial frame")
        {
            time.Advance(DefaultOpenTimeout / 2);

            // A part that one read takes whole: the header of the first frame and four bytes of its body.
            await load.SendAsync(bytes.AsMemory(0, Protocol.HeaderSize + Protocol.CheckSize), opening);
            time.Advance(DefaultOpenTimeout / 2);
            time.DeliverDueTimers();
            Assert.False(opening.IsCompleted, "The load ended at the deadline of its first wait, although a part of a frame came in it.");
            sinceLastByte = DefaultOpenTimeout / 2;
        }

        time.Advance(DefaultOpenTimeout - sinceLastByte - Tick);
        time.DeliverDueTimers();
        Assert.False(opening.IsCompleted, "The load ended a tick before its OpenTimeout.");

        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectEndedAsync(child, opening);
    }

    // The master replies to the Hello once its capture has started, so a write while that reply is held comes in the
    // catch-up; the catch-up waits for it after a part of its frame.
    [Fact]
    public async Task A_catch_up_waiting_for_its_next_byte_ends_one_OpenTimeout_after_its_last_byte_and_not_a_tick_before()
    {
        var time = new ControlledTime();
        using var reply = new HeldMasterSend(FrameKindEnum.HelloReply);
        await using var master = await OpenMasterAsync(reply.WaitAsync);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var load = HeldFrames.Start(master.ListenUri!, PassesTheHandshake);
        EngineDatabase? child = null;
        var catchingUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child = EngineDatabase.Create(ReplicationNodes.ChildOptions(load.Address, DefaultOpenTimeout), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildSocketRead = () =>
            {
                load.ObserveRead();
                if (Volatile.Read(ref child)?.State == LatticeDatabaseStateEnum.CatchingUp)
                {
                    catchingUp.TrySetResult();
                }
            },
        });
        await using var closing = child;
        var opening = child.OpenAsync().AsTask();
        await reply.EnteredAsync();
        var later = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 16));
        reply.Dispose();
        var bytes = await LoadAsync(load);
        await Eventually.HoldsAsync(() => load.Relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction),
            "The master did not send the transaction of the catch-up.");
        var transaction = TransactionPayload.SingleFrameAt(load.Relay, later.Position).Bytes;
        await load.WaitingAsync();
        await load.SendAsync(bytes);
        await catchingUp.Task.WaitAsync(Bound);

        time.Advance(DefaultOpenTimeout / 2);
        await load.SendAsync(transaction.AsMemory(0, Protocol.HeaderSize + Protocol.CheckSize), opening);
        time.Advance(DefaultOpenTimeout / 2);
        time.DeliverDueTimers();
        Assert.False(opening.IsCompleted, "The catch-up ended at the deadline of its first wait, although a part of a frame came in it.");

        time.Advance(DefaultOpenTimeout / 2 - Tick);
        time.DeliverDueTimers();
        Assert.False(opening.IsCompleted, "The catch-up ended a tick before its OpenTimeout.");

        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectEndedAsync(child, opening);
    }

    // At 1,000 bytes a second, a frame of the largest body takes more than a minute, twice the default OpenTimeout. No
    // deadline comes due while its bytes keep coming.
    [Fact]
    public async Task A_load_paced_at_a_thousand_bytes_a_second_over_several_full_frames_becomes_ready_under_the_default_OpenTimeout()
    {
        const int Portion = 1000;
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync();
        await Pieces.InsertAsync(master, 1, 1, dataBytes: 3 * Protocol.MaxDataBody);
        await using var load = HeldFrames.Start(master.ListenUri!, PassesTheHandshake);
        var child = OpenChild(load, time, DefaultOpenTimeout, out var opening);
        await using var closing = child;
        var bytes = await LoadAsync(load);
        Assert.True(bytes.Length > 3 * Protocol.MaxDataBody);
        await load.WaitingAsync();

        for (var sent = 0; sent < bytes.Length; sent += Portion)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(0, time.DeliverDueTimers());
            Assert.False(opening.IsFaulted, $"The load ended after {sent} of {bytes.Length} bytes.");
            await load.SendAsync(bytes.AsMemory(sent, Math.Min(Portion, bytes.Length - sent)), opening);
        }

        await opening.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Pieces.ExpectSame(master, child);
    }

    // Under an OpenTimeout of one second, every byte of the load comes a second less a tick after the one before,
    // except one gap in the first frame, after its header, which is a second and the ticks given.
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task A_load_whose_bytes_come_a_second_apart_less_a_tick_becomes_ready_and_a_gap_of_a_second_and_a_tick_ends_it(int ticks)
    {
        var openTimeout = TimeSpan.FromSeconds(1);
        var gapAt = Protocol.HeaderSize;
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync();
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var load = HeldFrames.Start(master.ListenUri!, PassesTheHandshake);
        var child = OpenChild(load, time, openTimeout, out var opening);
        await using var closing = child;
        var bytes = await LoadAsync(load);
        await load.WaitingAsync();

        for (var sent = 0; sent < bytes.Length; sent++)
        {
            time.Advance(sent == gapAt ? openTimeout + TimeSpan.FromTicks(ticks) : openTimeout - Tick);
            var delivered = time.DeliverDueTimers();
            if (sent == gapAt && ticks > 0)
            {
                Assert.Equal(1, delivered);
                await ExpectEndedAsync(child, opening);
                return;
            }

            Assert.False(opening.IsCompleted, $"The load ended after {sent} of {bytes.Length} bytes.");
            await load.SendAsync(bytes.AsMemory(sent, 1), opening);
        }

        await opening.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Pieces.ExpectSame(master, child);
    }

    private static bool PassesTheHandshake(WireFrame frame) => frame.Kind == FrameKindEnum.HelloReply;

    private static Task<EngineDatabase> OpenMasterAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? beforeSend = null) =>
        ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            ChildSilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
            BeforeMasterSend = beforeSend,
        });

    private static EngineDatabase OpenChild(HeldFrames load, ControlledTime time, TimeSpan openTimeout, out Task opening)
    {
        var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(load.Address, openTimeout), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildSocketRead = load.ObserveRead,
        });
        opening = child.OpenAsync().AsTask();
        return child;
    }

    // Every frame the master sent after its HelloReply, up to its LoadEnd, as the bytes the child is to read.
    private static async Task<byte[]> LoadAsync(HeldFrames load)
    {
        await Eventually.HoldsAsync(() => load.Relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.LoadEnd),
            "The master did not send the load.");
        var bytes = new List<byte>();
        foreach (var frame in load.Relay.FromMaster.SkipWhile(frame => frame.Kind != FrameKindEnum.HelloReply).Skip(1))
        {
            bytes.AddRange(frame.Bytes);
            if (frame.Kind == FrameKindEnum.LoadEnd)
            {
                break;
            }
        }

        return [.. bytes];
    }

    // The open fails saying that no byte was read for the timeout, never that nothing arrived.
    private static async Task ExpectEndedAsync(EngineDatabase child, Task opening)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Contains("no byte was read", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }
}
