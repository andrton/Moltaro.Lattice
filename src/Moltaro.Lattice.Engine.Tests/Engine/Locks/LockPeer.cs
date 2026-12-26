using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// Each test moves individual messages. Only the test decides when either
// endpoint learns of a lost connection, a grant or an applied position.
internal sealed class LockPeer
{
    private int _retirements;

    // What the application calls on the child.
    private readonly AdvisoryLocks _locks;

    public LockPeer(ulong history = 1, TimeSpan? slow = null, Action? notify = null, Action? retire = null,
        Func<ControlledTime, TimeProvider>? childTime = null)
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        var time = childTime?.Invoke(Time) ?? Time;
        Clock = new PositionClock(history, lifecycle, time);
        Options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            SlowPeerTimeout = slow ?? TimeSpan.FromSeconds(4),
            SynchronizationTimeout = TimeSpan.FromSeconds(7),
        };

        Client = new ChildLockConnection(Options, Clock, time, notify ?? (() => { }), () =>
        {
            Interlocked.Increment(ref _retirements);
            retire?.Invoke();
        }, new MemoryBudget());
        _locks = new AdvisoryLocks(Options, lifecycle, time);
        _locks.Attach(Client);
    }

    public ControlledTime Time { get; } = new();

    public LatticeDatabaseOptions Options { get; }

    public PositionClock Clock { get; }

    public ChildLockConnection Client { get; }

    public int Retirements => Volatile.Read(ref _retirements);

    public static MasterLockConnection Connect(EngineDatabase master) =>
        new((Moltaro.Lattice.Engine.Locks.AdvisoryLocks)master.Locks, master.Parts!.Clock, master.Budget);

    public static LockRequest Acquire(ulong id, string name = "team",
        LatticeLockModeEnum mode = LatticeLockModeEnum.Exclusive, TimeSpan timeout = default) =>
        new(LockRequestKindEnum.Acquire, id, name, mode, timeout);

    public static LockRequest Release(ulong id) => new(LockRequestKindEnum.Release, id);

    public static LockRequest Cancel(ulong id) => new(LockRequestKindEnum.Cancel, id);

    public static LockReply Retired(ulong id) => new(LockReplyKindEnum.Retired, id);

    public static async Task ErrorAsync(Task pending, LatticeErrorEnum code)
    {
        var error = await Assert.ThrowsAsync<LatticeException>(() => pending.WaitAsync(Bound));
        Assert.Equal(code, error.Error);
    }

    public Task<ILatticeLockHandle?> Request(string name = "team", LatticeLockModeEnum mode = LatticeLockModeEnum.Exclusive,
        TimeSpan timeout = default, bool tryOnly = false, CancellationToken cancellationToken = default)
    {
        var shared = mode == LatticeLockModeEnum.Shared;

        if (tryOnly)
        {
            return (shared ? _locks.TryAcquireSharedAsync(name, timeout, cancellationToken) : _locks.TryAcquireExclusiveAsync(name, timeout, cancellationToken)).AsTask();
        }

        return (shared ? _locks.AcquireSharedAsync(name, timeout, cancellationToken) : _locks.AcquireExclusiveAsync(name, timeout, cancellationToken)).AsTask()!;
    }

    public async Task<LockRequest> NextAsync()
    {
        LockRequest request = default;
        await Eventually.HoldsAsync(() => Client.TryDequeue(out request), "The child did not send its lock request.");
        return request;
    }

    // A timer armed after the controlled clock moved counts from the moved clock, so a test that moves
    // the clock past a reply deadline takes the request here, with the arm count read before the request
    // was made: it returns once that deadline is armed (ReplyDeadlineArmingTests).
    public async Task<LockRequest> NextArmedAsync(int arms)
    {
        var request = await NextAsync();
        await Eventually.HoldsAsync(() => Time.ArmCount > arms, "The child did not arm the reply deadline of its request.");
        return request;
    }

    public void Grant(ulong id, ulong sequence = 0) =>
        Client.Receive(new LockReply(LockReplyKindEnum.Granted, id, Clock.At(sequence)));

    public async Task<ILatticeLockHandle> HoldAsync(string name = "team")
    {
        var waiting = Request(name);
        var request = await NextAsync();
        Assert.Equal(Acquire(request.Id, name), request);
        Grant(request.Id);
        var held = await waiting.WaitAsync(Bound);
        Assert.NotNull(held);
        return held;
    }

    public void Apply(ulong sequence)
    {
        Clock.Publish(sequence);
        Clock.Wake();
    }

    public void Advance(TimeSpan by)
    {
        Time.Advance(by);
        Time.DeliverDueTimers();
    }
}
