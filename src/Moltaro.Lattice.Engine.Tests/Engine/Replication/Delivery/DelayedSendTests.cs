using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// A timer notification can be late. Run the sender before delivering any
// notification and observe what actually crossed the connection.
public sealed class DelayedSendTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // The change expires for a child that follows. For one that loads its age does not count, and its load ends whole.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_grows_too_old_during_a_pending_send_admits_no_further_frame_to_a_child_that_follows_and_every_one_to_a_child_that_loads(bool loading)
    {
        const int payload = 145_000;
        var time = new ControlledTime();
        var kind = loading ? FrameKindEnum.Blocks : FrameKindEnum.Transaction;
        var held = new HeldMasterSend(kind, () => time.Advance(Interval));
        EngineDatabase? listening = null;

        // A send does not look for expired history while something holds the lock of the writes (DeliveryTail.EnsureCanSend).
        // The background maintenance would do that at times.
        await using var master = await DeliveryMaster.OpenAsync(timeout: 3 * Interval, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = BeforeSendAsync,
            DisableBackgroundMaintenance = true,
        });
        listening = master;
        var pieces = master.Set<PieceSchema.Piece>();
        if (loading)
        {
            await pieces.InsertAsync(PieceSchema.Of(1, 8, data: payload)).AsTask().WaitAsync(Bound);
        }

        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address), new EngineTestInputs { Time = new StillTime() });
        var opening = child.OpenAsync().AsTask();
        using (held)
        {
            if (!loading)
            {
                await opening.WaitAsync(Bound);
                await Acknowledged.FirstAsync(master);
                await pieces.InsertAsync(PieceSchema.Of(1, 8, data: payload)).AsTask().WaitAsync(Bound);
            }

            await held.EnteredAsync();
            await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == kind && !frame.EndsABody),
                "The first frame did not reach the child.");
            Assert.True(master.Counters.PendingDeliveryBytes > 0);
            Assert.Equal(Interval.Ticks, time.GetTimestamp());

            // The first send made progress one second after publication. The
            // next send is two seconds old when history reaches three.
            time.Advance(2 * Interval);
        }

        if (loading)
        {
            await opening.WaitAsync(Bound);
            await Eventually.AtAsync(child, master.Position);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            Assert.Equal(1, ConnectionProbe.Count(master));
            return;
        }

        await relay.ChildEndedAsync();
        var sent = Assert.Single(relay.FromMaster, frame => frame.Kind == kind);
        Assert.False(sent.EndsABody);
        Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(0, master.Counters.PendingDeliveryBytes);

        async ValueTask BeforeSendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            // HelloReply is sent after the capture registered. The insert is a
            // change to the child, older than the first frame of its load.
            if (loading && WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.HelloReply)
            {
                await listening!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound, token);
            }

            await held.WaitAsync(bytes, token);
        }
    }

    [Fact]
    public async Task Registering_the_first_send_timer_does_not_restart_the_interval()
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.HelloReply);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Interval, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = held.WaitAsync,

            // The next timestamp the master takes is that of its first send. The wait for the Hello, which reads the
            // clock as well, has ended.
            BeforeChildLoadReservation = _ => time.OnNextTimestamp(() => time.Advance(Interval)),
        });
        // A child retries a disconnect before HelloReply. The relay accepts exactly
        // one connection so a subsequent attempt cannot hide the expired first one. The open ends by its timeout, which has
        // to pass, so it runs on the time of the machine.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.ShortOpenTimeout),
            new EngineTestInputs { DeliveryTime = TimeProvider.System });
        var opening = child.OpenAsync().AsTask();

        using (held)
        {
            await held.EnteredAsync();
            Assert.Equal(1, time.DeliverDueTimers());
            await held.CancelledAsync();
        }

        var error = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind == FrameKindEnum.HelloReply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_cannot_be_sent_after_the_send_or_shutdown_deadline(bool shuttingDown)
    {
        var time = new ControlledTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = new HeldMasterSend(FrameKindEnum.WriteReply);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Interval, inputs: new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterSend = shuttingDown ? null : held.WaitAsync,
            BeforeMasterReplyDrain = shuttingDown ? PauseDrainAsync : null,
        });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() });
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 9)).AsTask();
        Task? closing = null;

        try
        {
            await (shuttingDown ? entered.Task.WaitAsync(Bound) : held.EnteredAsync());
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);
            if (shuttingDown)
            {
                // The refusal has not even started a send. Only the common grace period can expire.
                await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "A send was still pending before shutdown.");
                closing = master.CloseAsync().AsTask();
                await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The listener did not start its grace period.");
            }

            time.Advance(Interval);
        }
        finally
        {
            release.TrySetResult();
            held.Dispose();
        }

        var error = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        await (closing ?? master.CloseAsync().AsTask()).WaitAsync(Bound);
        await relay.ChildEndedAsync();
        Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind is FrameKindEnum.Closed or FrameKindEnum.WriteReply);
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
        Assert.Equal(0, time.LiveTimers);

        async ValueTask PauseDrainAsync(CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(Bound, token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_held_Closed_cannot_be_sent_after_the_first_deadline(bool earlierHistory)
    {
        var time = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.Closed);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Interval,
            inputs: new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = held.WaitAsync });
        // Withhold the change so no Applied can decide the outcome in place of the sender.
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == FrameKindEnum.Transaction ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() });
        if (earlierHistory)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
            await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Transaction)
                && time.ArmedTimers == 1, "The master did not finish sending the change.");
            time.Advance(Interval / 2);
        }

        var closing = master.CloseAsync().AsTask();
        using (held)
        {
            await held.EnteredAsync();
            time.Advance(earlierHistory ? Interval / 2 : Interval);
        }

        await closing.WaitAsync(Bound);
        await relay.ChildEndedAsync();
        Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(0, time.LiveTimers);
    }
}
