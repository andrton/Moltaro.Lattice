using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A child that has the whole load tells its master that it lives while it applies the last changes and builds its indexes
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"), and the master ends one that says nothing for as long as it
// ends a silent child that follows.
public sealed class SignsOfLifeDuringTheBuildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_build_outlasts_the_silence_its_master_bears_keeps_its_connection_by_a_heartbeat_at_once_and_one_at_every_interval(bool again)
    {
        await using var nodes = await BuildingChild.OpenAsync(again);
        await nodes.FirstSignOfLifeAsync();

        for (var interval = 1; interval <= 7; interval++)
        {
            await nodes.PassAnIntervalAsync();
            Assert.Equal(1 + interval, nodes.Heartbeats);
        }

        Assert.Equal((1, 0), (nodes.Cursors, nodes.Claims));
        await nodes.ReadyWithOneLoadAsync();
    }

    // The child has everything up to its master's position by then, so it becomes ready and comes back with it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_sender_stands_still_during_the_build_is_ended_at_the_silence_and_not_a_tick_before_and_comes_back_without_another_load(bool again)
    {
        using var sending = new HeldEngineCallback();
        await using var nodes = await BuildingChild.OpenAsync(again);
        await nodes.FirstSignOfLifeAsync();
        await nodes.Signs.CountFromTheLastSendAsync();
        nodes.BeforeChildSend = _ => sending.Hold();
        Pass(nodes.Signs.Time, Interval);
        await sending.ReachedAsync();

        await MasterWaitsAsync(nodes.Silence);
        PassAllButATick(nodes.Silence, SilenceTimeout);
        Assert.Equal((1, 0), (nodes.Cursors, nodes.Claims));
        PassTheLastTick(nodes.Silence);
        await Eventually.HoldsAsync(() => nodes.Claims == 1, "The master did not end the child that gave no sign of life.");

        nodes.BeforeChildSend = null;
        sending.Release();
        await nodes.BackWithOneLoadAsync();
    }

    // The reload waits for a view callback of the application, and the child reads nothing meanwhile, not even that its load
    // has come whole. Windows drops what had come when the connection is reset, and the child loads once more; Linux still
    // gives it, and the child may become ready with it and come back.
    [Fact]
    public async Task A_child_whose_view_callback_outlasts_the_silence_of_its_master_loses_the_connection_says_so_and_is_back_after_the_callback()
    {
        await using var nodes = await BuildingChild.FollowAsync();
        using var inside = new HeldEngineCallback();
        var viewing = OwnThread.Run(() => nodes.Child.Set("Piece").TryView(1L, _ =>
        {
            inside.Hold();
            return true;
        }, out _));
        await inside.ReachedAsync(viewing);
        await nodes.LoseTooMuchAsync();
        await nodes.SentTheLoadAsync();

        await MasterWaitsAsync(nodes.Silence);
        PassAllButATick(nodes.Silence, SilenceTimeout);
        Assert.Equal((1, 0), (nodes.Cursors, nodes.Claims));
        PassTheLastTick(nodes.Silence);
        await MasterServesAsync(nodes.Master, children: 0);

        Assert.False(inside.HasContinued);
        var reasons = new ConcurrentQueue<LatticeStatusReasonEnum>();
        inside.Release();
        await Eventually.HoldsAsync(() =>
        {
            reasons.Enqueue(nodes.Child.GetLocalStatus().Reason);
            return Returning.FollowsAt(nodes.Child, nodes.Master.Position);
        }, () => $"The child is not back after the callback: {Returning.Describe(nodes.Child)}.");
        Assert.True(await viewing.WaitAsync(Bound));
        Assert.DoesNotContain(LatticeStatusReasonEnum.ReloadFailed, reasons);
        Assert.InRange(nodes.Loads, 1, 2);
        Pieces.ExpectSameAt(nodes.Master, nodes.Child);
    }
}
