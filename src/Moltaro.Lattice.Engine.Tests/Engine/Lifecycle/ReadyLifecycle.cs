using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

// The lifecycle of its own, in Ready, that a standalone clock or protection of reads is built on. A test
// closes, faults or loses them through it, as the database does: it sets the mark, then wakes the clock.
internal static class ReadyLifecycle
{
    public static InstanceLifecycle Of(object owner)
    {
        var lifecycle = new InstanceLifecycle(owner);

        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        return lifecycle;
    }
}
