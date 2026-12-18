using Moltaro.Lattice.Engine.Positions;

namespace Moltaro.Lattice.Engine.Locks;

// Owner's gate protects queue membership, the timer and registration.
// Remove both before completing. Neither cleanup waits for a running callback.
internal sealed class LockWaiter
{
    private static readonly TimeSpan ShortestDelay = TimeSpan.FromMilliseconds(1);

    private readonly AdvisoryLocks _owner;
    private readonly TimeProvider _time;
    private readonly long _started;
    private readonly TimeSpan _timeout;
    private readonly ITimer _timer;
    private CancellationTokenRegistration _registration;

    public LockWaiter(AdvisoryLocks owner, string name, LatticeLockModeEnum mode,
        TimeProvider time, TimeSpan timeout, CancellationToken token, MasterClaim? remote)
    {
        Name = name;
        Mode = mode;
        Token = token;
        Remote = remote;
        _owner = owner;
        _time = time;
        _started = time.GetTimestamp();
        _timeout = timeout;
        Node = new LinkedListNode<LockWaiter>(this);
        _timer = time.CreateTimer(Notify, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string Name { get; }
    public LatticeLockModeEnum Mode { get; }
    public CancellationToken Token { get; }
    public MasterClaim? Remote { get; }
    public LinkedListNode<LockWaiter> Node { get; }
    public TimeSpan Remaining => _timeout - _time.GetElapsedTime(_started);
    public TaskCompletionSource<ILatticeLockHandle?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Start()
    {
        Arm(Remaining);
        _registration = Token.UnsafeRegister(Notify, this);
    }

    public void Arm(TimeSpan remaining)
    {
        var delay = PositionClock.TimerDelay(remaining);
        _timer.Change(delay < ShortestDelay ? ShortestDelay : delay, Timeout.InfiniteTimeSpan);
    }

    private static void Notify(object? state)
    {
        var waiter = (LockWaiter)state!;
        waiter._owner.Wake(waiter);
    }

    public void Remove()
    {
        Node.List!.Remove(Node);
        _registration.Unregister();
        _timer.Dispose();
    }
}
