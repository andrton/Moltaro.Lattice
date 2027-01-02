using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 6: the Waiting frames and the open clocks on both sides. The master holds each
// turn before its HelloReply (HeldReplies); the connections ahead of the child are connections of the test.
// The master and the child each have a clock of delivery of their own, which the probe moves together.
public sealed class WaitingClockProbes
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    // Turns free every six tenths of the OpenTimeout, on both sides; in all the child waits 2.4 times the
    // OpenTimeout of its master and of its own, and loads.
    [Fact]
    public async Task A_child_sent_Waiting_for_longer_than_both_OpenTimeouts_in_all_is_not_ended_by_either_side_and_loads()
    {
        var masterTime = new ControlledTime();
        var childTime = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DeliveryTime = masterTime,
            BeforeMasterSend = replies.WaitAsync,
        }, OpenTimeout);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var ahead = await HoldTheLineAsync(master, replies, count: 4);

        try
        {
            await using var child = TurnChild.Start(master, new EngineTestInputs { DeliveryTime = childTime }, OpenTimeout);
            await TurnMaster.WaitingAsync(master, 4);
            await MasterSilence.AwaitReceiveAsync(childTime);

            for (var freed = 1; freed <= 4; freed++)
            {
                // Every connection still in the line waits for a whole OpenTimeout since the last turn that freed.
                await masterTime.AdvanceOnceArmedAsync(OpenTimeout, OpenTimeout * 0.6, timers: 4 - freed + 1);
                childTime.Advance(OpenTimeout * 0.6);
                childTime.DeliverDueTimers();
                Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.Child.State);
                Assert.Equal(4 - freed + 1, master.LoadTurns!.Waiting);

                var arms = childTime.ArmCount;
                replies.PassOne();

                if (freed < 4)
                {
                    await Eventually.HoldsAsync(() => child.WaitingFrames == freed, "The child was not sent Waiting for a freed turn.");
                    await MasterSilence.AwaitReceiveAsync(childTime, arms);
                }
            }

            await replies.EnteredAsync(5);
            replies.Dispose();
            await child.ReleaseAsync();
            Pieces.ExpectSameAt(master, child.Child);
        }
        finally
        {
            foreach (var peer in ahead)
            {
                peer.Dispose();
            }
        }
    }

    // The child's clock is at its OpenTimeout, not delivered yet, when a Waiting arrives: the frame restarts the
    // open clock from that instant. One tick before the next OpenTimeout it still waits; at it, it fails with
    // Unavailable and the message of a turn that did not come.
    [Fact]
    public async Task A_Waiting_that_arrives_at_the_instant_of_the_childs_OpenTimeout_restarts_its_open_clock()
    {
        var childTime = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { Time = new StillTime(), BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var ahead = await HoldTheLineAsync(master, replies, count: 2);

        try
        {
            await using var child = TurnChild.Start(master, new EngineTestInputs { DeliveryTime = childTime }, OpenTimeout);
            await TurnMaster.WaitingAsync(master, 2);
            await Eventually.HoldsAsync(() => childTime.HasTimerDueIn(OpenTimeout), "The child does not wait for what its master sends first.");

            childTime.Advance(OpenTimeout);
            var arms = childTime.ArmCount;
            replies.PassOne();
            await Eventually.HoldsAsync(() => child.WaitingFrames == 1, "The child was not sent Waiting for a freed turn.");
            await MasterSilence.AwaitReceiveAsync(childTime, arms);
            childTime.DeliverDueTimers();
            Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.Child.State);

            await childTime.AdvanceOnceArmedAsync(OpenTimeout, OpenTimeout - Tick);
            Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.Child.State);

            childTime.Advance(Tick);
            childTime.DeliverDueTimers();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => child.Opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Contains(nameof(LatticeDatabaseOptions.ConcurrentChildLoadLimit), failure.Message);
        }
        finally
        {
            replies.Dispose();

            foreach (var peer in ahead)
            {
                peer.Dispose();
            }
        }
    }

    // The first connection holds the turn before its HelloReply, and the others wait for one in order.
    private static async Task<List<Peer>> HoldTheLineAsync(EngineDatabase master, HeldReplies replies, int count)
    {
        var handshake = await Handshake.RecordSettledAsync(master);
        var peers = new List<Peer>();

        replies.Hold();

        try
        {
            for (var index = 0; index < count; index++)
            {
                var peer = await Peer.ConnectAsync(master.ListenUri!);
                peers.Add(peer);
                await peer.SendAsync(handshake.Hello);

                if (index == 0)
                {
                    await replies.EnteredAsync(1);
                }
                else
                {
                    await TurnMaster.WaitingAsync(master, index);
                }
            }
        }
        catch
        {
            // The caller gets no peer to end: the peers connected so far end with the failure.
            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            throw;
        }

        return peers;
    }
}
