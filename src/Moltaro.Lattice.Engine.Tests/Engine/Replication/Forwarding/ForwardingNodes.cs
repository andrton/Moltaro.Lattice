using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A master and one child of the tests of a forwarded write that waits for memory on the master. The master is
// MemoryOnly, or durable when a test gives it a store; it listens on loopback, counts its native memory, the
// loads it serves and the attempts of a piece that waits, and runs the action a test gives at the next forwarded
// frame it accepts. Its operation clock and the child's clock of delivery move only when a test moves them, so
// that a call arrives with exactly the child's SlowPeerTimeout left (TimeLeft) and a wait of the master ends at
// half of it (Deadline).
internal sealed class ForwardingNodes : IAsyncDisposable
{
    public const long Limit = 4L * InstanceBudget.Segment;

    public static readonly TimeSpan TimeLeft = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan Deadline = TimeLeft / 2;

    private readonly ConcurrentQueue<long> _loads = new();

    private readonly ConcurrentQueue<long> _pieceAttempts = new();

    private readonly ConcurrentQueue<LatticeOperationId> _operations = new();

    private Action? _atRequestFrame;

    private Action? _atChildAdmission;

    private Action? _atLoadReservation;

    private FrameRelay? _relay;

    private ForwardingNodes()
    {
    }

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    // The master's operation clock (EngineTestInputs.OperationTime).
    public ControlledTime Time { get; } = new();

    public CountingNativeAllocator Allocator { get; } = new();

    // The attempts of loads to reserve their memory at their turn: one while the child keeps its first
    // connection and no other child loads.
    public int Loads => _loads.Count;

    // The bytes of each of those attempts.
    public IReadOnlyCollection<long> LoadReservations => _loads;

    // The bytes of each attempt of a piece the master's connection could not hold.
    public IReadOnlyCollection<long> PieceAttempts => _pieceAttempts;

    // The child's clock of delivery, which moves only when a test moves it.
    public ControlledTime ChildTime { get; } = new();

    // What the master has received of the child and not read (ConnectionProbe.Unread). A frame the child's socket has
    // taken arrives later, at the pace of the system.
    public long UnreadBytes => ConnectionProbe.Unread(Master);

    // The operation ID the child gave its last write.
    public LatticeOperationId LastOperation => _operations.Last();

    // Whether the master stores through a provider: its write path is then the durable one.
    public bool Durable { get; private set; }

    // A relay lets a test reset the connection or read its frames. A durable master gives every attempt of its
    // store an hour, so that no attempt ends while its clock moves to a deadline.
    public static async Task<ForwardingNodes> OpenAsync(LatticeSchema? schema = null, IPersistence? persistence = null,
        TimeSpan? admissionTimeout = null, bool relay = false, long limit = Limit, ControlledProvider? store = null,
        TimeSpan? timeLeft = null, ControlledTime? delivery = null, Func<LockReply, ValueTask>? lockReply = null,
        TimeSpan? synchronizationTimeout = null)
    {
        var nodes = new ForwardingNodes { Durable = store is not null };
        try
        {
            nodes.Master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = schema ?? PieceSchema.Schema,
                PersistenceMode = store is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
                PersistenceProvider = store,
                PersistenceAttemptTimeout = store is null ? new LatticeDatabaseOptions().PersistenceAttemptTimeout : TimeSpan.FromHours(1),
                ListenUri = LoopbackAddresses.NextListenUri(),
                MemoryLimit = limit,
                OperationAdmissionTimeout = admissionTimeout ?? new LatticeDatabaseOptions().OperationAdmissionTimeout,
            }, nodes.Inputs(persistence, delivery, lockReply));
            await ReplicationNodes.OpenListeningAsync(nodes.Master);
            if (store is not null)
            {
                await DurableMaster.WatchingAsync(nodes.Time);
            }

            nodes._relay = relay ? FrameRelay.Start(nodes.Master.ListenUri!) : null;
            nodes.Child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = nodes._relay?.Address ?? nodes.Master.ListenUri,
                MemoryLimit = limit,
                SlowPeerTimeout = timeLeft ?? TimeLeft,
                SynchronizationTimeout = synchronizationTimeout ?? Bound,
                OperationSubmitting = nodes._operations.Enqueue,
            }, new EngineTestInputs
            {
                DeliveryTime = nodes.ChildTime,

                // The SynchronizationTimeout a test gives passes by itself.
                PositionWaitTime = TimeProvider.System,
                DisableBackgroundMaintenance = true,
                BeforeChildWriteAdmission = (_, _) => Interlocked.Exchange(ref nodes._atChildAdmission, null)?.Invoke(),
            });
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    // Runs the action once, at the next forwarded frame the master accepts.
    public void AtNextRequestFrame(Action action) => Volatile.Write(ref _atRequestFrame, action);

    // Runs the action once, on the thread of the next write the child admits, once the child has charged its
    // request and before the request is queued (EngineTestInputs.BeforeChildWriteAdmission).
    public void AtNextChildAdmission(Action action) => Volatile.Write(ref _atChildAdmission, action);

    // Runs the action once, on the thread of the next attempt of a load to reserve its memory, before the attempt
    // (EngineTestInputs.BeforeChildLoadReservation).
    public void AtNextLoadReservation(Action action) => Volatile.Write(ref _atLoadReservation, action);

    // Holds the memory of the master at the next forwarded frame it accepts, leaving the room given, until the
    // returned hold is disposed; runs the step given first.
    public IDisposable LeaveAtNextRequestFrame(long room, Action? first = null)
    {
        var hold = new FrameHold();
        AtNextRequestFrame(() =>
        {
            first?.Invoke();
            hold.Hold(() => LeaveAbout(Master, room, out _));
        });
        return hold;
    }

    // Inserts a small piece of each key on the master, in one batch, and waits until the child has applied it and the
    // nodes are at rest.
    public async Task StoreAsync(params long[] keys)
    {
        var batch = Master.CreateWriteBatch();
        foreach (var key in keys)
        {
            batch.Insert(PieceSchema.Of(key, 8));
        }

        var stored = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await Child.WaitForPositionAsync(stored.Position, Bound);
        await Settled.WaitAsync(Master, Child);
    }

    // Stores piece 1, holds a read of it inside the protection (HeldRead), and grows the primary index of Piece
    // under the read: the read then holds the tables the growth retired, more than the estimate of an insert,
    // which the publishing thread leaves retired since neither threshold of a look is reached.
    public async Task<HeldRead> HoldRetiredMemoryAsync()
    {
        await StoreAsync(1);
        var read = await HeldRead.StartAsync(Master, () => Master.Set<PieceSchema.Piece>().Get(1L)?.Id);

        try
        {
            await StoreAsync([.. Enumerable.Range(2, 199).Select(key => (long)key)]);
            Assert.True(Master.Counters.RetiredIndexBytes >= UnitEstimate(1) + 1024,
                $"The tables retired under the read hold {Master.Counters.RetiredIndexBytes} bytes, too few for an insert and its margin.");
            return read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }

    // Waits until the write has begun to wait on the master and its deadline is armed on the operation clock:
    // the clock has armed a timer since it read arms. A write that ends first fails the test with its outcome.
    public async Task ExpectDeadlineArmedAsync(Task write, int arms)
    {
        await Eventually.HoldsAsync(() => write.IsCompleted || Time.ArmCount > arms,
            "The master armed no deadline for the write that waits.");

        if (write.IsCompleted)
        {
            await write;
            Assert.Fail("The write ended instead of waiting on the master.");
        }
    }

    // A wait for memory, for a slot or for a piece ends Unavailable at its deadline, not executed. The deadline
    // lies the time given after now, Deadline unless given. One tick before, no timer of the operation clock is
    // due or disarmed and the master still holds the wait (holds, where the master shows it); then at it.
    public async Task ExpectEndedAtTheDeadlineAsync(Task write, Func<bool>? holds = null, TimeSpan? left = null)
    {
        var armed = Time.ArmedTimers;

        Time.Advance((left ?? Deadline) - Tick);
        Assert.Equal(0, Time.DeliverDueTimers());
        Assert.Equal(armed, Time.ArmedTimers);
        Assert.True(holds?.Invoke() ?? true, "The master no longer held the wait one tick before its deadline.");
        Assert.False(write.IsCompleted, "The write ended before half of its time left had passed.");

        Time.Advance(Tick);
        await Eventually.HoldsAsync(() =>
        {
            Time.DeliverDueTimers();
            return write.IsCompleted;
        }, "The write did not end at half of its time left.");

        var failure = await Assert.ThrowsAsync<LatticeException>(() => write);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Null(failure.CommittedPosition);
    }

    // Waits until a piece of a forwarded request has made the attempts given, its first as it comes to the line
    // of memory. An attempt is counted before the piece is marked as the waiter of the budget, so a test that
    // needs the piece to wait waits for Budget.HasWaiter too. A write that ends first fails the test with its outcome.
    public async Task ExpectPieceAttemptsAsync(Task write, int attempts)
    {
        await Eventually.HoldsAsync(() => write.IsCompleted || _pieceAttempts.Count >= attempts,
            $"No piece of the forwarded request made {attempts} attempts to reserve its bytes.");

        if (write.IsCompleted)
        {
            await write;
            Assert.Fail("The write ended instead of waiting for the memory of its piece.");
        }

        Assert.Equal(attempts, _pieceAttempts.Count);
    }

    // Waits until a piece of a forwarded request is marked as the waiter of the budget, which follows the count of
    // its attempt. A write that ends first fails the test with its outcome.
    public async Task ExpectPieceWaitingAsync(Task write)
    {
        await Eventually.HoldsAsync(() => write.IsCompleted || Master.Budget.HasWaiter,
            "The piece is not marked as the waiter of the budget.");

        if (write.IsCompleted)
        {
            await write;
            Assert.Fail("The write ended instead of waiting for the memory of its piece.");
        }
    }

    // The child is still connected through its first connection, and an insert of a piece of the key through it
    // commits, after which the nodes are at rest. The memory of the master is to be free again.
    public async Task ExpectTheChildKeptItsMasterAsync(long key)
    {
        await ExpectTheChildKeptItsMasterAsync(child => child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask());

        Assert.Equal(key, Master.Set<PieceSchema.Piece>().Get(key)?.Id);
    }

    // As above, with the write given. A write that does not wait arms no timer of the operation clock; a durable
    // master arms the timers of the turns of its store there, so only a MemoryOnly master is held to it.
    public async Task ExpectTheChildKeptItsMasterAsync(Func<EngineDatabase, Task<LatticeWriteResult>> write)
    {
        Assert.Equal(LatticeConnectionStateEnum.Connected, Child.GetLocalStatus().Connection);
        var arms = Time.ArmCount;

        var written = await write(Child).WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.True(Durable || arms == Time.ArmCount, "A write that did not wait armed a timer of the operation clock.");
        Assert.Equal(1, Loads);
        await Settled.WaitAsync(Master, Child);
    }

    // The master is at rest (HeldInventory.ExpectAtRest). A durable master charges bytes its inventory does not
    // report (Memory.Breaker.DurableUpdateAdmissionProbes), so it is held only to its native memory and its peak.
    public void ExpectAtRest()
    {
        if (!Durable)
        {
            HeldInventory.ExpectAtRest(Master, Allocator);
            return;
        }

        var held = Master.InspectHeld();
        Assert.Equal(Allocator.OutstandingBytes, (long)held.GrantedSegments * held.SegmentBytes);
        Assert.InRange(held.Peak, held.Charged, Master.Counters.MemoryLimit);
    }

    // Resets the connection between the child and the master; only with a relay.
    public void Cut() => _relay!.Cut();

    // The frames the child and the master exchanged; only with a relay.
    public FrameRelay Relay => _relay!;

    // The master holds no connection any more: the one of its child has ended.
    public bool HoldsNoConnection() =>
        ConnectionProbe.NoneHeld(Master);

    public async ValueTask DisposeAsync()
    {
        if (Child is not null)
        {
            await Child.DisposeAsync().AsTask().WaitAsync(Bound);
        }

        if (_relay is not null)
        {
            await _relay.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    private EngineTestInputs Inputs(IPersistence? persistence, ControlledTime? delivery, Func<LockReply, ValueTask>? lockReply) => new()
    {
        Allocator = Allocator,
        DisableBackgroundMaintenance = true,
        OperationTime = Time,
        DeliveryTime = delivery,

        // Its heartbeats go out by themselves: a master that waits for memory reads nothing from its child, and learns that
        // the connection was reset by the next one it sends.
        SilenceTime = TimeProvider.System,
        Persistence = persistence,
        BeforeChildLoadReservation = bytes =>
        {
            _loads.Enqueue(bytes);
            Interlocked.Exchange(ref _atLoadReservation, null)?.Invoke();
        },
        BeforeForwardedPieceReservation = _pieceAttempts.Enqueue,
        ObserveMasterRequestFrame = _ => Interlocked.Exchange(ref _atRequestFrame, null)?.Invoke(),
        BeforeMasterLockReply = lockReply,
    };

    // A hold of the memory of the master made on the master's connection, or never when the test disposes it
    // first; disposed by the test or by the frame hook, once.
    private sealed class FrameHold : IDisposable
    {
        private readonly Lock _lock = new();

        private IDisposable? _held;

        private bool _disposed;

        public void Hold(Func<IDisposable> hold)
        {
            lock (_lock)
            {
                if (!_disposed && _held is null)
                {
                    _held = hold();
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                _held?.Dispose();
                _held = null;
            }
        }
    }
}
