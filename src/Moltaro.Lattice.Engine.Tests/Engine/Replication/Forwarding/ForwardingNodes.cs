using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A master and one child of the tests of a forwarded write that waits for memory on the master. The master is
// MemoryOnly, listens on loopback, counts its native memory, the loads it serves and the attempts of a piece
// that waits, and runs the action a test gives at the next forwarded frame it accepts. Its operation clock moves
// only when a test moves it, and the child's clock of delivery never moves, so that every call arrives with
// exactly the child's SlowPeerTimeout left (TimeLeft) and a wait of the master ends at half of it (Deadline).
internal sealed class ForwardingNodes : IAsyncDisposable
{
    public const long Limit = 4L * InstanceBudget.Segment;

    public static readonly TimeSpan TimeLeft = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan Deadline = TimeLeft / 2;

    public static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // The structures of a connection on a master that report arrays (HeldInventory.Structures).
    private static readonly string[] ConnectionStructures = ["FrameConnection", "MessageAssembler", "BlockImport", "RootFramer", "TransferBuffer"];

    private readonly ConcurrentQueue<long> _loads = new();

    private readonly ConcurrentQueue<long> _pieceAttempts = new();

    private readonly ConcurrentQueue<LatticeOperationId> _operations = new();

    private Action? _atRequestFrame;

    private FrameRelay? _relay;

    private ForwardingNodes()
    {
    }

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    // The master's operation clock (EngineTestInputs.OperationTime).
    public ControlledTime Time { get; } = new();

    public CountingNativeAllocator Allocator { get; } = new();

    // The loads the master served: one while the child keeps its first connection.
    public int Loads => _loads.Count;

    // The bytes of each attempt of a piece the master's connection could not hold.
    public IReadOnlyCollection<long> PieceAttempts => _pieceAttempts;

    // The operation ID the child gave its last write.
    public LatticeOperationId LastOperation => _operations.Last();

    // A relay between the child and the master, so that a test can reset their connection, when one is asked
    // for; the persistence step of the master, and its admission timeout, when they are given.
    public static async Task<ForwardingNodes> OpenAsync(LatticeSchema? schema = null, IPersistence? persistence = null,
        TimeSpan? admissionTimeout = null, bool relay = false)
    {
        var nodes = new ForwardingNodes();
        try
        {
            nodes.Master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                Schema = schema ?? PieceSchema.Schema,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                ListenUri = MasterAndChild.Loopback,
                MemoryLimit = Limit,
                OperationAdmissionTimeout = admissionTimeout ?? new LatticeDatabaseOptions().OperationAdmissionTimeout,
            }, nodes.Inputs(persistence));
            await ListenFailure.ExplainAsync(BoundedWait.ForAsync(nodes.Master.OpenAsync().AsTask(), "The open of the master"));
            nodes._relay = relay ? FrameRelay.Start(nodes.Master.ListenUri!) : null;
            nodes.Child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
            {
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = nodes._relay?.Address ?? nodes.Master.ListenUri,
                MemoryLimit = Limit,
                SlowPeerTimeout = TimeLeft,
                SynchronizationTimeout = Bound,
                OperationSubmitting = nodes._operations.Enqueue,
            }, new EngineTestInputs
            {
                DeliveryTime = new ControlledTime(),
                DisableBackgroundMaintenance = true,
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

    // Holds the memory of the master at the next forwarded frame it accepts, leaving the room given, until the
    // returned hold is disposed.
    public IDisposable LeaveAtNextRequestFrame(long room)
    {
        var hold = new FrameHold();
        AtNextRequestFrame(() => hold.Hold(() => LeaveAbout(Master, room, out _)));
        return hold;
    }

    // Inserts a small piece of each key on the master, in one batch, and waits until the child has applied it.
    public async Task StoreAsync(params long[] keys)
    {
        var batch = Master.CreateWriteBatch();
        foreach (var key in keys)
        {
            batch.Insert(PieceSchema.Of(key, 8));
        }

        var stored = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await Child.WaitForPositionAsync(stored.Position, Bound);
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

    // A wait for memory or for a slot ends with Unavailable at its deadline (EndsAtTheDeadlineAsync).
    public async Task<LatticeException> ExpectEndedAtTheDeadlineAsync(Task write)
    {
        var failure = await EndsAtTheDeadlineAsync(write);

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        return failure;
    }

    // Moves the operation clock to one tick before the deadline and then to it: the write still waits one
    // tick before, and at the deadline it fails with no committed position; the failure is returned.
    public async Task<LatticeException> EndsAtTheDeadlineAsync(Task write)
    {
        Time.Advance(Deadline - Tick);
        Time.DeliverDueTimers();
        Assert.False(write.IsCompleted, "The write ended before half of its time left had passed.");

        Time.Advance(Tick);
        await Eventually.HoldsAsync(() =>
        {
            Time.DeliverDueTimers();
            return write.IsCompleted;
        }, "The write did not end at half of its time left.");

        var failure = await Assert.ThrowsAsync<LatticeException>(() => write);
        Assert.Null(failure.CommittedPosition);
        return failure;
    }

    // Waits until a piece of a forwarded request has made the attempts given, its first when it joined the line
    // of memory. A write that ends first fails the test with its outcome.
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

    // The child is still connected through its first connection, and an insert of a piece of the key through it
    // commits. The memory of the master is to be free again.
    public async Task ExpectTheChildKeptItsMasterAsync(long key)
    {
        await ExpectTheChildKeptItsMasterAsync(child => child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask());

        Assert.Equal(key, Master.Set<PieceSchema.Piece>().Get(key)?.Id);
    }

    // As above, with the write given.
    public async Task ExpectTheChildKeptItsMasterAsync(Func<EngineDatabase, Task<LatticeWriteResult>> write)
    {
        Assert.Equal(LatticeConnectionStateEnum.Connected, Child.GetLocalStatus().Connection);

        var written = await write(Child).WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.Equal(1, Loads);
    }

    // Resets the connection between the child and the master; only with a relay.
    public void Cut() => _relay!.Cut();

    // The master holds no array of a connection any more: the one of its child has ended.
    public bool HoldsNoConnection() =>
        !Master.InspectHeld().Arrays.Any(array => ConnectionStructures.Contains(array.Owner));

    public async ValueTask DisposeAsync()
    {
        if (Child is not null)
        {
            await Child.DisposeAsync();
        }

        if (_relay is not null)
        {
            await _relay.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync();
        }
    }

    private EngineTestInputs Inputs(IPersistence? persistence) => new()
    {
        Allocator = Allocator,
        DisableBackgroundMaintenance = true,
        OperationTime = Time,
        Persistence = persistence,
        BeforeChildLoadReservation = _loads.Enqueue,
        BeforeForwardedPieceReservation = _pieceAttempts.Enqueue,
        ObserveMasterRequestFrame = _ => Interlocked.Exchange(ref _atRequestFrame, null)?.Invoke(),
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
