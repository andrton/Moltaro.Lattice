using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Writes;

// What the caller of a write gets that did not run because its master or its connection ended. Neither the master nor the
// child knows whether the call repeats an earlier one, so the text speaks of this call alone.
internal static class NotExecutedFailure
{
    public const string ThisCall = "This call was not executed, but an earlier call may have run under its ID.";

    public static LatticeException Because(string cause, Exception? inner = null) => new(LatticeErrorEnum.Unavailable, $"{cause} {ThisCall}", inner);

    public static LatticeException OfFault() => Because("The database is Faulted and serves nothing until a new instance is opened.");

    // Of an instance that has ended: ObjectDisposedException after its close, as for every operation.
    public static Exception OfEnd(LifecycleState state) => state.IsClosed ? state.ReadRefusal() : OfFault();
}
