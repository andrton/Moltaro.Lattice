using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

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
        using var child = await SettledPeer.ConnectAsync(stalled.Master);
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

    // The time of the child runs from the fault, and that of the store once the move is given up, so the child ends first and
    // adds nothing: the close takes OpenTimeout and two attempts at the most, those of the move included.
    [Fact]
    public async Task A_Faulted_master_gives_its_child_and_its_store_their_time_side_by_side()
    {
        await using var stalled = await OpenBesideAMoveAsync();
        using var child = await SettledPeer.ConnectAsync(stalled.Master);
        var release = stalled.HoldClose();
        await stalled.LoseLeadershipAsync(id: 2);
        await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Closed);
        await Eventually.HoldsAsync(() => stalled.Clock.HasTimerDueIn(SlowPeerTimeout),
            () => $"The Faulted master gives its child no time to end. The clock: {stalled.Clock.Describe()}.");
        var closing = stalled.Master.CloseAsync().AsTask();

        var before = await PassAsync(stalled.Clock, Attempt, () => release.HasBegun, passed => Waits(stalled, passed));
        var left = SlowPeerTimeout - before * Attempt;
        await stalled.Clock.AdvanceOnceArmedAsync(left, left - Tick);
        ConnectionProbe.ExpectOneStands(stalled.Master);
        stalled.Move(Tick);
        await ConnectionProbe.NoneAsync(stalled.Master);
        Assert.False(closing.IsCompleted, "The close ended before the time of its store was up.");

        await stalled.Clock.AdvanceOnceArmedAsync(OpenTimeout - left, OpenTimeout - left);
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

    private static string Waits(StalledMaster stalled, int attempts) =>
        $"After {attempts} attempts the close has not told its child, or not begun to let its store go. The clock: {stalled.Clock.Describe()}.";
}
