namespace Moltaro.Lattice.Engine.Lifecycle;

// The lifecycle of one instance: the one place that says how far the instance has opened and whether it
// has closed, faulted or, on a child, lost its master. Every decision of an outcome reads it, so that two
// conditions that hold at once are ranked by the stage of the operation and not by which mark another
// field happened to show first.
//
// It is one int word: the phase (Created, Connecting, Loading, CatchingUp, Ready) and three end marks,
// Faulted, Lost and Closed.
// - Every change is one interlocked operation on the word, so a reader sees the phase and the marks of
//   one moment.
// - The phase moves on under the lock of the state of the database; an end mark may be set from any
//   thread.
// - An end mark is set once and never cleared. Lost is set only on a child.
//
// A mark decides nothing by being set: the database wakes the position waiters after it sets one,
// outside every lock, and each decision reads the word again when it fixes its outcome. The narrative
// is in docs/design/milestone-1-engine-contract.md.
internal sealed class InstanceLifecycle
{
    // The refusal of every member until the lifecycle is built, and the one reason for which a test of
    // the lifecycle or of the precedence of outcomes is skipped until then.
    internal const string NotBuilt = "The one lifecycle of the instance is not implemented yet.";

    // Makes the lifecycle of an instance in Created. The owner is the object a read refused after the
    // close is disposed of, for its message.
    public InstanceLifecycle(object owner)
    {
        throw new NotSupportedException(NotBuilt);
    }

    // The word as one moment: the phase and the marks read together.
    public LifecycleState Read() =>
        throw new NotSupportedException(NotBuilt);

    // Moves the phase on. The marks it does not change.
    public void Enter(LatticeDatabaseStateEnum phase) =>
        throw new NotSupportedException(NotBuilt);

    // Sets Closed. True when this call set it, false when it was already set.
    public bool TryClose() =>
        throw new NotSupportedException(NotBuilt);

    // Sets Faulted. True when this call set it, false when it was already set.
    public bool TryFault() =>
        throw new NotSupportedException(NotBuilt);

    // For a child: sets Lost, when the connection to its master has ended for good.
    public void Lose() =>
        throw new NotSupportedException(NotBuilt);
}
