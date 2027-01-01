using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The longest time of a close: a call of a checkpoint is out, a child does not end its side, and the provider does not return
// from the close of the session (docs/design/milestone-1-engine-contract.md, "A call that does not return").
public sealed class CloseWithASilentChildTests
{
    private static readonly TimeSpan SlowPeerTimeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    // The child may believe that it holds a lock until it knows of the close, so the store goes only after it.
    [Fact]
    public async Task A_Ready_master_gives_its_child_SlowPeerTimeout_before_its_store_OpenTimeout()
    {
        await using var stalled = await OpenBesideAMoveAsync();
        using var child = await ConnectAsync(stalled.Master);
        var release = stalled.HoldClose();
        var closing = stalled.Master.CloseAsync().AsTask();
        var told = child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Closed);

        Assert.Equal(2, await PassAsync(stalled.Clock, Attempt, () => told.IsCompleted, passed => Waits(stalled, passed)));
        await stalled.Clock.AdvanceOnceArmedAsync(SlowPeerTimeout, SlowPeerTimeout - Tick);
        Assert.False(release.HasBegun, "The master let its store go before its child had ended its side.");
        stalled.Move(Tick);
        await release.BegunAsync();
        stalled.Move(OpenTimeout);
        await stalled.ExpectNotReleasedAsync(closing, release);
    }

    // It lets its store go from its fault on, so the child adds nothing: both times are 30 s, and one move of the clock ends
    // them. With that the close takes two attempts at the most, those of the move included.
    [Fact]
    public async Task A_Faulted_master_gives_its_child_and_its_store_their_time_side_by_side()
    {
        await using var stalled = await OpenBesideAMoveAsync();
        using var child = await ConnectAsync(stalled.Master);
        var release = stalled.HoldClose();
        await stalled.LoseLeadershipAsync(id: 2);
        var closing = stalled.Master.CloseAsync().AsTask();
        var told = child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Closed);

        var before = await PassAsync(stalled.Clock, Attempt, () => told.IsCompleted && release.HasBegun, passed => Waits(stalled, passed));
        await stalled.Clock.AdvanceOnceArmedAsync(OpenTimeout, OpenTimeout, timers: 2);
        await PassAsync(stalled.Clock, Attempt, () => closing.IsCompleted,
            passed => $"The close has not ended after its child, its store and {before + passed} attempts. The clock: {stalled.Clock.Describe()}.", most: 2 - before);
        await stalled.ExpectNotReleasedAsync(closing, release);
    }

    // The move of the base does not return, and the engine waits for it two attempts at the most.
    private static async Task<StalledMaster> OpenBesideAMoveAsync()
    {
        var stalled = await OpenAsync(checkpointBytes: 1, listenUri: LoopbackAddresses.NextListenUri());
        var move = stalled.HoldNextBaseCall(BaseCallKindEnum.Move);
        await stalled.ResultAsync(stalled.Insert(1));
        await move.BegunAsync();
        return stalled;
    }

    // A child that has everything, so that nothing but the close counts time against it.
    private static async Task<Peer> ConnectAsync(EngineDatabase master)
    {
        var handshake = await Handshake.RecordSettledAsync(master);
        var child = await Peer.ConnectAsync(master.ListenUri!);
        await child.SendAsync(handshake.Hello);
        await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await child.SendAppliedAsync(master.Position.Sequence);
        await Acknowledged.FirstAsync(master);
        return child;
    }

    private static string Waits(StalledMaster stalled, int attempts) =>
        $"After {attempts} attempts the close has not told its child, or not begun to let its store go. The clock: {stalled.Clock.Describe()}.";
}
