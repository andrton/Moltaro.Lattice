using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The lifecycle of its own, in Ready, that a scenario builds a standalone position clock or protection
// of reads on, as an open database gives them its own. A scenario closes them through it, as the
// database does: it sets the mark, then wakes the clock.
internal static class ReadyLifecycle
{
    public static InstanceLifecycle Of(object owner)
    {
        var lifecycle = new InstanceLifecycle(owner);

        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        return lifecycle;
    }
}
