namespace Moltaro.Lattice.Engine.Lifecycle;

// The lifecycle of one instance: the one place that says how far the instance has opened and whether it
// has closed, faulted or, on a child, lost its master. Every decision of an outcome reads it, so that two
// conditions that hold at once are ranked by the stage of the operation and not by which mark another
// field happened to show first.
//
// One int holds the phase (Created, Connecting, Loading, CatchingUp, Ready), the end marks
// (Faulted, Lost and Closed) and the maintenance and retirement failure marks. Every read
// loads it, so it lies alone on its cache lines (LifecycleLine).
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
    // The low bits of the word hold the phase, a value of LatticeDatabaseStateEnum from Created (0) to
    // Ready (4); the bits above them are the end marks.
    internal const int PhaseBits = 7;

    internal const int FaultedMark = 8;

    internal const int LostMark = 16;

    internal const int ClosedMark = 32;

    internal const int MaintenanceStoppedMark = 64;

    internal const int UncertainMaintenanceMark = 128;

    internal const int UncertainRetirementMark = 256;

    // The object a read refused after the close is disposed of, for its message.
    private readonly object _owner;

    // Created, with no mark.
    private LifecycleLine _word;

    // Makes the lifecycle of an instance in Created. The owner is the object a read refused after the
    // close is disposed of, for its message.
    public InstanceLifecycle(object owner)
    {
        _owner = owner;
    }

    // The refusal of an operation of a database that faulted: Unavailable, for good.
    public static LatticeException FaultedRefusal() =>
        new(LatticeErrorEnum.Unavailable, "The database is Faulted: it cannot guarantee coherent state and serves no data until a new instance is opened.");

    // The word as one moment: the phase and the marks read together.
    public LifecycleState Read() => new(Volatile.Read(ref _word.Value), _owner);

    // Moves the phase on. The marks it does not change: a mark set meanwhile makes the exchange fail, and
    // the phase is put beside it on the next round.
    public void Enter(LatticeDatabaseStateEnum phase)
    {
        var word = Volatile.Read(ref _word.Value);

        while (true)
        {
            var found = Interlocked.CompareExchange(ref _word.Value, (word & ~PhaseBits) | (int)phase, word);

            if (found == word)
            {
                return;
            }

            word = found;
        }
    }

    // Sets Closed. True when this call set it, false when it was already set.
    public bool TryClose() => TrySet(ClosedMark);

    // Sets Faulted. True when this call set it, false when it was already set.
    public bool TryFault() => TrySet(FaultedMark);

    public void StopMaintenance() => TrySet(MaintenanceStoppedMark);

    // One publication for the fault and the decision to abandon the reclamation cursor.
    public void FaultStorage(bool maintenance)
    {
        var marks = FaultedMark | UncertainRetirementMark;
        if (maintenance)
        {
            marks |= UncertainMaintenanceMark;
        }

        Interlocked.Or(ref _word.Value, marks);
    }

    // For a child: sets Lost, when the connection to its master has ended for good. Only the waits for a position read
    // it; a request reads the end of its own connection (Child.Forwarding.PendingRequests).
    public void Lose() => TrySet(LostMark);

    private bool TrySet(int mark) => (Interlocked.Or(ref _word.Value, mark) & mark) == 0;
}
