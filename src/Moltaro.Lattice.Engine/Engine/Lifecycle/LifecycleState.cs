namespace Moltaro.Lattice.Engine.Lifecycle;

// The word of an InstanceLifecycle as read at one moment. A decision reads it once and ranks the
// conditions it shows; reading it again may show a later moment. It is a copy and never changes.
//
// Lost is no public state: a child that lost its master stays Ready and serves its reads, and its
// position waits and its writes report the loss on their own.
internal readonly struct LifecycleState
{
    // How far the instance had opened: Created, Connecting, Loading, CatchingUp or Ready. The marks do
    // not change it.
    public LatticeDatabaseStateEnum Phase =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    public bool IsClosed =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    public bool IsFaulted =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    // For a child: its connection to its master has ended for good.
    public bool IsLost =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    // Closed or Faulted: a new read is refused (ThrowForRead).
    public bool RefusesReads =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    // The public state: Closed when closed, otherwise Faulted when faulted, otherwise the phase.
    public LatticeDatabaseStateEnum State =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);

    // The refusal of a read: ObjectDisposedException after Closed, otherwise Unavailable after a fault.
    // It returns when neither mark is set.
    public void ThrowForRead() =>
        throw new NotSupportedException(InstanceLifecycle.NotBuilt);
}
