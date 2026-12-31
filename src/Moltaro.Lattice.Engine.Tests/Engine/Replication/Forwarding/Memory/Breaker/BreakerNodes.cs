using System.Collections.Concurrent;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// A master and one child as ForwardingNodes gives them, for the probes that need what it does not offer: a
// step at each attempt of a piece that waits (BeforePiece), the socket sends of the child, a relay, the clock of
// the master's heartbeats and the native memory of the child. The clocks move only when a probe moves them; the
// child's SlowPeerTimeout is ForwardingNodes.TimeLeft.
internal sealed class BreakerNodes : IAsyncDisposable
{
    private static readonly TimeSpan ChildSilence = TimeSpan.FromDays(1);

    private readonly ConcurrentQueue<long> _pieceAttempts = new();

    private Action? _atChildAdmission;

    private FrameRelay? _relay;

    private BreakerNodes()
    {
    }

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    public ControlledTime Time { get; } = new();

    public ControlledTime ChildTime { get; } = new();

    // The clock of the idle sends of the master (EngineTestInputs.SilenceTime): it sends no heartbeat unless a
    // probe moves it. The child bears the silence of its master for a day.
    public ControlledTime Silence { get; } = new();

    public CountingNativeAllocator Allocator { get; } = new();

    public CountingNativeAllocator ChildAllocator { get; } = new();

    public IReadOnlyCollection<long> PieceAttempts => _pieceAttempts;

    // The sender of the child, once it has admitted a write.
    public ChildSender? Sender { get; private set; }

    // Runs on the thread of each attempt of a piece, after it is counted and before the budget is asked.
    public Action<int, long>? BeforePiece { get; set; }

    // With asks, the receives of that end of the link go through them.
    public static async Task<BreakerNodes> OpenAsync(LatticeSchema? schema = null, long limit = ForwardingNodes.Limit, long? childLimit = null,
        Func<Socket, ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>>? send = null, bool relay = false,
        SocketAsks? asksOfTheMaster = null, SocketAsks? asksOfTheChild = null)
    {
        var nodes = new BreakerNodes();
        try
        {
            nodes.Master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = schema ?? PieceSchema.Schema,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                ListenUri = LoopbackAddresses.NextListenUri(),
                MemoryLimit = limit,
            }, new EngineTestInputs
            {
                Allocator = nodes.Allocator,
                DisableBackgroundMaintenance = true,
                OperationTime = nodes.Time,

                // Apart: a heartbeat comes due while the time a request may wait stands still.
                SilenceTime = nodes.Silence,
                BeforeForwardedPieceReservation = nodes.OnPiece,
                SocketReceive = asksOfTheMaster is null ? null : asksOfTheMaster.ReceiveAsync,
            });
            await ReplicationNodes.OpenListeningAsync(nodes.Master);
            nodes._relay = relay ? FrameRelay.Start(nodes.Master.ListenUri!) : null;
            nodes.Child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = nodes._relay?.Address ?? nodes.Master.ListenUri,
                MemoryLimit = childLimit ?? limit,
                SlowPeerTimeout = ForwardingNodes.TimeLeft,
                PeerSilenceTimeout = ChildSilence,
                SynchronizationTimeout = Bound,
            }, new EngineTestInputs
            {
                Allocator = nodes.ChildAllocator,
                DeliveryTime = nodes.ChildTime,
                DisableBackgroundMaintenance = true,
                ChildSocketSend = send,
                SocketReceive = asksOfTheChild is null ? null : asksOfTheChild.ReceiveAsync,
                BeforeChildWriteAdmission = (sender, _) =>
                {
                    nodes.Sender = sender;
                    Interlocked.Exchange(ref nodes._atChildAdmission, null)?.Invoke();
                },
            });
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    // A heartbeat of the master comes due: a third of the PeerSilenceTimeout of the child has passed.
    public void PassAHeartbeat()
    {
        Silence.Advance(ChildSilence / 3);
        Silence.DeliverDueTimers();
    }

    // Runs the action once, on the thread of the next write the child admits, once the child has charged its
    // request and before the request is queued (EngineTestInputs.BeforeChildWriteAdmission).
    public void AtNextChildAdmission(Action action) => Volatile.Write(ref _atChildAdmission, action);

    // Inserts a small piece of each key on the master, in one batch, and waits until the child has applied it.
    public async Task StoreAsync(params long[] keys)
    {
        var batch = Master.CreateWriteBatch();
        foreach (var key in keys)
        {
            batch.Insert(PieceSchema.Of(key, 8));
        }

        var stored = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await Child.WaitForPositionAsync(stored.Position, Bound).AsTask().WaitAsync(Bound);
    }

    // The master holds no connection: the one of its child has ended.
    public bool HoldsNoConnection() =>
        ConnectionProbe.NoneHeld(Master);

    // Another child of the master, with the options of the first and its own clock of delivery; the caller
    // disposes it.
    public Task<EngineDatabase> OpenAnotherChildAsync(ControlledTime deliveryTime) =>
        ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = Master.ListenUri,
            MemoryLimit = Master.Counters.MemoryLimit,
            SlowPeerTimeout = ForwardingNodes.TimeLeft,
            PeerSilenceTimeout = ChildSilence,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs
        {
            DeliveryTime = deliveryTime,
            DisableBackgroundMaintenance = true,
        });

    // Resets the connection between the child and the master; only with a relay.
    public void Cut() => _relay!.Cut();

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

    private void OnPiece(long bytes)
    {
        _pieceAttempts.Enqueue(bytes);
        BeforePiece?.Invoke(_pieceAttempts.Count, bytes);
    }
}
