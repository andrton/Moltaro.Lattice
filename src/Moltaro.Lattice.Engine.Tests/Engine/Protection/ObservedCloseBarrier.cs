namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// Observes when close has finished waiting for counted operations. The full CloseAsync task can
// also be waiting for the child connection or the lock of the writes.
internal static class ObservedCloseBarrier
{
    public static Task DrainedOf(EngineDatabase database) => database.Barrier.Drained;
}
