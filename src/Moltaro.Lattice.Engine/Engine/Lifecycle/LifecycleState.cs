namespace Moltaro.Lattice.Engine.Lifecycle;

// The word of an InstanceLifecycle as read at one moment. A decision reads it once and ranks the
// conditions it shows; reading it again may show a later moment. It is a copy and never changes.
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

    // Closed or Faulted: the instance serves nothing any more.
    public bool HasEnded => (_word & (InstanceLifecycle.ClosedMark | InstanceLifecycle.FaultedMark)) != 0;

    // The load of a child has ended and the next one is not served yet.
    public bool IsReloading => (_word & InstanceLifecycle.ReloadingMark) != 0;

    // Either of the two: a new read is refused (ReadRefusal).
    public bool RefusesReads => (_word & (InstanceLifecycle.ClosedMark | InstanceLifecycle.FaultedMark | InstanceLifecycle.ReloadingMark)) != 0;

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

    // ObjectDisposedException after Closed, otherwise Unavailable after a fault. It returns when neither mark is set.
    public void ThrowIfEnded()
    {
        if (HasEnded)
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

    // The refusal of an operation that needs the database open and none of its data: a child that loads again answers it.
    public void ThrowIfNotOpen()
    {
        if (!IsReloading || HasEnded)
        {
            ThrowIfNotReady();
        }
    }

    // The refusal of an operation that needs the instance Ready, for a decision that returns it: that of an instance that
    // has ended, then Unavailable before Ready. Null for a Ready instance that refuses nothing.
    public Exception? RefusalIfNotReady()
    {
        if (HasEnded)
        {
            return ReadRefusal();
        }

        if (Phase != LatticeDatabaseStateEnum.Ready)
        {
            return new LatticeException(LatticeErrorEnum.Unavailable, $"The database is {Phase}, not Ready.");
        }

        return null;
    }

    // The refusal of a read that was refused: ObjectDisposedException when closed, Unavailable otherwise. A state read after
    // the refusal tells its reason too: Closed and Faulted stay, and where neither is set the load of the read has ended,
    // even if the child serves the next one by now.
    public Exception ReadRefusal()
    {
        if (IsClosed)
        {
            return new ObjectDisposedException(_owner.GetType().FullName);
        }

        return IsFaulted
            ? InstanceLifecycle.FaultedRefusal()
            : new LatticeException(LatticeErrorEnum.Unavailable, "The child loads its database again from its master, which ended this read. Start it again: a new read waits for the new load.");
    }
}
