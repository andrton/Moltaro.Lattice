namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

// The one reason for which a test of the lifecycle of the instance and of the precedence of outcomes is
// skipped: the test states the behavior of the one lifecycle (InstanceLifecycle), which the engine does
// not have yet.
internal static class LifecycleNotBuilt
{
    public const string Reason = "The one lifecycle of the instance is not implemented yet.";
}
