namespace Moltaro.Lattice.Engine.Lifecycle;

// How far one instance has opened, and whether it loads again, has closed, faulted or failed in its maintenance: the one
// word every decision of an outcome reads (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance").
// Every change is one interlocked operation, so a reader sees the phase and the marks of one moment. The phase and the mark
// of a reload move under the lock of the state of the database. Any thread can set the other marks, which are never
// cleared. Whoever sets one wakes the waits.
internal sealed class InstanceLifecycle
{
    // The low bits of the word hold the phase, a value of LatticeDatabaseStateEnum from Created (0) to
    // Ready (4); the bits above them are the end marks.
    internal const int PhaseBits = 7;

    internal const int FaultedMark = 8;

    internal const int ClosedMark = 16;

    // A child loads its database again: from the end of its load to Ready with the next one. With the two marks before it,
    // it refuses a read, whose test of the three fits one byte.
    internal const int ReloadingMark = 32;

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

    // Moves the phase on. Ready ends a reload. The other marks it does not change.
    public void Enter(LatticeDatabaseStateEnum phase) =>
        Change(phase == LatticeDatabaseStateEnum.Ready ? PhaseBits | ReloadingMark : PhaseBits, (int)phase);

    // The load a child served has ended: it is not Ready from the moment on at which a read is refused.
    public void BeginReload() => Change(PhaseBits, (int)LatticeDatabaseStateEnum.Loading | ReloadingMark);

    // A mark set meanwhile makes the exchange fail, and the change is made beside it on the next round.
    private void Change(int cleared, int set)
    {
        var word = Volatile.Read(ref _word.Value);

        while (true)
        {
            var found = Interlocked.CompareExchange(ref _word.Value, (word & ~cleared) | set, word);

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

    private bool TrySet(int mark) => (Interlocked.Or(ref _word.Value, mark) & mark) == 0;
}
