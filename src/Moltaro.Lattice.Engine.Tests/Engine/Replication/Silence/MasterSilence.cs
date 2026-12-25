using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

internal static class MasterSilence
{
    // Of a child; and how often its master then gives a sign of life: a third of it, in whole milliseconds.
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(6_666);

    internal static WireFrame Heartbeat(ulong sequence) =>
        WireFrame.Make((FrameKindEnum)13, 0, 0, sequence, []);

    internal static Task AwaitReceiveAsync(ControlledTime time, int after = 0) =>
        Eventually.HoldsAsync(() => time.ArmedTimers == 1 && time.ArmCount > after,
            "The child did not begin its next wait for a frame.");

    internal static async Task ExpectLossAsync(EngineDatabase child, ControlledTime time, LatticePosition position)
    {
        await child.FollowingTask!.WaitAsync(Bound);
        var status = child.GetLocalStatus();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.MasterTimeout, status.Reason);
        Assert.Equal(position, status.Position);
        Assert.Equal(0, status.QueuedWrites);
        Assert.Equal(0, time.LiveTimers);
    }
}
