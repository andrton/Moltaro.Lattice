using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A child that waits for a turn counts its OpenTimeout on its clock of delivery and starts it again at
// each Waiting frame (the remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit): while turns free
// more often than its OpenTimeout it waits, however long in all, and opens when its turn comes; a whole
// OpenTimeout without a freed turn fails its open with Unavailable, holding nothing, and once a turn has
// freed the message says that no turn to load freed and names the setting. The master, patient, holds each
// turn before its HelloReply (HeldReplies) and lets one go at a time; the connections ahead of the child
// are connections of the test (Peer). The child arms its wait on its clock before it reads the next frame,
// and a test moves that clock only once it has (MasterSilence.AwaitReceiveAsync).
public sealed class ChildTurnTimeoutTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_child_sent_Waiting_more_often_than_its_OpenTimeout_waits_longer_than_it_in_all_and_opens_when_its_turn_comes()
    {
        var time = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var ahead = await HoldTheLineAsync(master, replies, count: 3);
        await using var child = TurnChild.Start(master, new EngineTestInputs { DeliveryTime = time }, OpenTimeout);
        await TurnMaster.WaitingAsync(master, 3);
        await MasterSilence.AwaitReceiveAsync(time);

        try
        {
            // Each step lets one turn go after six tenths of the OpenTimeout: the child is never left a
            // whole OpenTimeout without a Waiting frame, and waits 1.8 times its OpenTimeout in all.
            for (var freed = 1; freed <= 3; freed++)
            {
                time.Advance(OpenTimeout * 0.6);
                time.DeliverDueTimers();
                Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.Child.State);

                var arms = time.ArmCount;
                replies.PassOne();

                if (freed < 3)
                {
                    await Eventually.HoldsAsync(() => child.WaitingFrames == freed, "The child was not sent Waiting for a freed turn.");
                    await MasterSilence.AwaitReceiveAsync(time, arms);
                }
            }

            await replies.EnteredAsync(4);
            replies.Dispose();
            await child.ReleaseAsync();

            Assert.Equal(2, child.WaitingFrames);
            Pieces.ExpectSameAt(master, child.Child);
        }
        finally
        {
            Dispose(ahead);
        }
    }

    // With no Waiting frame the OpenTimeout runs from the start of the open, with one from that frame.
    [Theory(Skip = TurnsAndSendDeadlines.NotImplemented)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_child_left_its_whole_OpenTimeout_without_a_freed_turn_fails_its_open_with_Unavailable_and_holds_nothing(int waitingFrames)
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var ahead = await HoldTheLineAsync(master, replies, count: 2);
        await using var child = TurnChild.Start(master, new EngineTestInputs { DeliveryTime = time, Allocator = allocator }, OpenTimeout);
        await TurnMaster.WaitingAsync(master, 2);
        await MasterSilence.AwaitReceiveAsync(time);

        try
        {
            if (waitingFrames == 1)
            {
                var arms = time.ArmCount;
                replies.PassOne();
                await Eventually.HoldsAsync(() => child.WaitingFrames == 1, "The child was not sent Waiting for a freed turn.");
                await MasterSilence.AwaitReceiveAsync(time, arms);
            }

            time.Advance(OpenTimeout - Tick);
            time.DeliverDueTimers();
            Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.Child.State);
            Assert.False(child.Opening.IsCompleted);

            time.Advance(Tick);
            time.DeliverDueTimers();

            var failure = await Assert.ThrowsAsync<LatticeException>(() => child.Opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, child.Child.State);
            allocator.ExpectEverythingReturned();
            await TurnMaster.WaitingAsync(master, 1 - waitingFrames);

            if (waitingFrames == 1)
            {
                Assert.Contains("turn", failure.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(nameof(LatticeDatabaseOptions.ConcurrentChildLoadLimit), failure.Message);
            }
        }
        finally
        {
            Dispose(ahead);
        }
    }

    // The first connection holds the turn before its HelloReply, and the others wait for one in order.
    private static async Task<List<Peer>> HoldTheLineAsync(EngineDatabase master, HeldReplies replies, int count)
    {
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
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

            return peers;
        }
        catch
        {
            Dispose(peers);
            throw;
        }
    }

    private static void Dispose(List<Peer> peers)
    {
        foreach (var peer in peers)
        {
            peer.Dispose();
        }
    }
}
