using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// A timer notification can be late. Run the sender before delivering any
// notification and observe what actually crossed the connection.
public sealed class DelayedSendTests
{
    private const string Pending = "The master does not yet check elapsed time before sending after a delay.";

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    [Fact(Skip = Pending)]
    public async Task Registering_the_first_send_timer_does_not_restart_the_interval()
    {
        ControlledTime? time = null;
        time = new ControlledTime(afterFirstTimestamp: () => time!.Advance(Interval));
        var held = new HeldMasterSend(FrameKindEnum.HelloReply);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Interval,
            inputs: new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = held.WaitAsync });
        // A child retries a disconnect before HelloReply. The relay accepts exactly
        // one connection so a subsequent attempt cannot hide the expired first one.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.ShortOpenTimeout));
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

    [Theory(Skip = Pending)]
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
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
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

    [Theory(Skip = Pending)]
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
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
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
