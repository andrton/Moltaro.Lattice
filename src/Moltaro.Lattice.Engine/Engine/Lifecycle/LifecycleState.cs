namespace Moltaro.Lattice.Engine.Lifecycle;

// The word of an InstanceLifecycle as read at one moment. A decision reads it once and ranks the
// conditions it shows; reading it again may show a later moment. It is a copy and never changes.
//
// Lost is no public state: a child that lost its master stays Ready and serves its reads, and its
// position waits and its writes report the loss on their own.
internal readonly struct LifecycleState
{
    private readonly int _word;

    // The object a read refused after the close is disposed of, for its message.
    private readonly object _owner;

    public LifecycleState(int word, object owner)
    {
        _word = word;
        _owner = owner;
    }

    // How far the instance had opened: Created, Connecting, Loading, CatchingUp or Ready. The marks do
    // not change it.
    public LatticeDatabaseStateEnum Phase => (LatticeDatabaseStateEnum)(_word & InstanceLifecycle.PhaseBits);

    public bool IsClosed => (_word & InstanceLifecycle.ClosedMark) != 0;

    public bool IsFaulted => (_word & InstanceLifecycle.FaultedMark) != 0;

    public bool RetirementUncertain => (_word & InstanceLifecycle.UncertainRetirementMark) != 0;

    public LatticeMaintenanceFailureEnum MaintenanceFailure
    {
        get
        {
            if ((_word & InstanceLifecycle.UncertainMaintenanceMark) != 0)
            {
                return LatticeMaintenanceFailureEnum.IntegrityUncertain;
            }

            return (_word & InstanceLifecycle.MaintenanceStoppedMark) != 0
                ? LatticeMaintenanceFailureEnum.StoppedBeforeMutation
                : LatticeMaintenanceFailureEnum.None;
        }
    }

    // For a child: its connection to its master has ended for good.
    public bool IsLost => (_word & InstanceLifecycle.LostMark) != 0;

    // Closed or Faulted: a new read is refused (ThrowForRead).
    public bool RefusesReads => (_word & (InstanceLifecycle.ClosedMark | InstanceLifecycle.FaultedMark)) != 0;

    // The public state: Closed when closed, otherwise Faulted when faulted, otherwise the phase.
    public LatticeDatabaseStateEnum State
    {
        get
        {
            if (IsClosed)
            {
                return LatticeDatabaseStateEnum.Closed;
            }

            return IsFaulted ? LatticeDatabaseStateEnum.Faulted : Phase;
        }
    }

    // The refusal of a read: ObjectDisposedException after Closed, otherwise Unavailable after a fault.
    // It returns when neither mark is set.
    public void ThrowForRead()
    {
        if (RefusesReads)
        {
            throw ReadRefusal();
        }
    }

    // The refusal of an operation that needs the instance Ready (RefusalIfNotReady).
    public void ThrowIfNotReady()
    {
        if (RefusalIfNotReady() is { } refusal)
        {
            throw refusal;
        }
    }

    // The refusal of an operation that needs the instance Ready, for a decision that returns it: the
    // refusal of a read, then Unavailable before Ready. Null for a Ready instance that refuses nothing.
    public Exception? RefusalIfNotReady()
    {
        if (RefusesReads)
        {
            return ReadRefusal();
        }

        if (Phase != LatticeDatabaseStateEnum.Ready)
        {
            return new LatticeException(LatticeErrorEnum.Unavailable, $"The database is {Phase}, not Ready.");
        }

        return null;
    }

    // What ThrowForRead throws, for a state that refuses reads: ObjectDisposedException when closed,
    // Unavailable otherwise.
    public Exception ReadRefusal() =>
        IsClosed ? new ObjectDisposedException(_owner.GetType().FullName) : InstanceLifecycle.FaultedRefusal();
}
