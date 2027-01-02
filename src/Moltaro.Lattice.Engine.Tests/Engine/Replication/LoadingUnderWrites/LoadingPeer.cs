using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A master and a child made by hand that loads and says what the test gives. The master's clocks of delivery, of the
// silence of its children and of its own idle sends move only when the test moves them. For the master a child that loads
// again is the same as one that loads for the first time: both say that they hold nothing.
internal sealed class LoadingPeer : IAsyncDisposable
{
    public const int BasePieces = 3;

    private readonly Guid _instance = Guid.NewGuid();
    private readonly List<Peer> _peers = [];
    private Handshake _handshake = null!;

    public ControlledTime Delivery { get; } = new();

    public ControlledTime Silence { get; } = new();

    public ControlledTime Sends { get; } = new();

    public EngineDatabase Master { get; private set; } = null!;

    // Of a Durable master.
    public ControlledProvider? Store { get; private init; }

    // The last connection of the child.
    public Peer Peer => _peers[^1];

    // The position at which the load ends when nobody writes while the database is sent.
    public LatticePosition Loaded { get; private set; }

    public int Cursors => Read(() => Master.Parts!.Delivery.CursorCount);

    public int Claims => Read(() => Master.Parts!.Delivery.ClaimCount);

    // The master holds small pieces, beside large ones that the sockets cannot take when the child does not read.
    public static async Task<LoadingPeer> OpenAsync(bool durable, long? limit = null, bool largeBase = false,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? beforeSend = null)
    {
        var nodes = new LoadingPeer { Store = durable ? new ControlledProvider() : null };
        try
        {
            nodes.Master = await DeliveryMaster.OpenAsync(limit, silence: SilenceTimeout, store: nodes.Store, inputs: new EngineTestInputs
            {
                // Each apart, so that a test shows which of them ends a child that loads, and which does not.
                DeliveryTime = nodes.Delivery,
                ChildSilenceTime = nodes.Silence,
                SilenceTime = nodes.Sends,
                BeforeMasterSend = beforeSend,
            });
            nodes._handshake = await Handshake.RecordSettledAsync(nodes.Master);
            await Pieces.InsertAsync(nodes.Master, 1, BasePieces, dataBytes: 16).WaitAsync(TestWait.Bound);
            if (largeBase)
            {
                await Pieces.InsertAsync(nodes.Master, 1 + BasePieces, 8, dataBytes: 1024 * 1024).WaitAsync(TestWait.Bound);
            }

            nodes.Loaded = nodes.Master.Position;
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    // Another child connects and asks for the database.
    public async Task<Peer> AskAsync(Guid? instance = null)
    {
        var peer = await ConnectAsync();
        await peer.SendAsync(_handshake.HelloWith(_handshake.Child with { Instance = instance ?? _instance }));
        return peer;
    }

    // The child has the start of its load and reads nothing more: the master stands in the middle of the base.
    public async Task StandInBaseAsync()
    {
        await AskAsync();
        await Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.HelloReply);
        Assert.Equal(1, Master.Counters.ActiveCaptures);
    }

    // The child has the whole load and builds its indexes, for all its master can tell.
    public async Task LoadAsync()
    {
        await AskAsync();
        await ReceiveLoadAsync();
    }

    public async Task ReceiveLoadAsync()
    {
        await Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await MasterWaitsForAllAsync();
    }

    // The same instance comes back with what it had loaded.
    public async Task<IReadOnlyList<WireFrame>> ComeBackAsync(Func<WireFrame, bool> last)
    {
        await ConnectAsync();
        await Peer.SendAsync(_handshake.HelloWith(_handshake.Child with
        {
            Instance = _instance,
            DatabaseId = _handshake.Master.DatabaseId,
            SchemaFingerprint = _handshake.Master.SchemaFingerprint,
            History = Loaded.History,
            Leadership = Loaded.Leadership,
            Sequence = Loaded.Sequence,
        }));
        return await Peer.ReceiveUntilAsync(last);
    }

    // The master has read the frame, and its wait for the next byte has begun again, at a time of its own.
    public async Task SendAsync(Peer peer, WireFrame frame)
    {
        await MasterWaitsForAllAsync();
        var taken = ConnectionProbe.Taken(Master);
        Silence.Advance(Tick);
        await peer.SendAsync(frame);
        await MasterHasReadAsync(Master, Silence, taken + 1);
    }

    public Task HeartbeatAsync() => SendAsync(Peer, MasterSilence.Heartbeat(Peer.NextStreamSequence));

    public Task ConfirmAsync(ulong applied) => ConfirmAsync(Peer, applied);

    public Task ConfirmAsync(Peer peer, ulong applied) => SendAsync(peer, Peer.AppliedFrame(applied, peer.NextStreamSequence));

    // Pieces without data, each of the bytes given in the tail.
    public async Task WriteAsync(int count, int bytes = DeliveryStreamTests.Small)
    {
        var pieces = Master.Set<PieceSchema.Piece>();
        for (var index = 0; index < count; index++)
        {
            await pieces.InsertAsync(PieceSchema.Of((long)Master.Position.Sequence + 1_000, 8 + bytes - DeliveryStreamTests.Small)).AsTask().WaitAsync(TestWait.Bound);
        }
    }

    public static void Pass(ControlledTime time, TimeSpan span)
    {
        time.Advance(span);
        time.DeliverDueTimers();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var peer in _peers)
        {
            peer.Dispose();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync().AsTask().WaitAsync(TestWait.Bound);
        }
    }

    // The master has done what a child sees before it: it waits for the next byte of each child that has its load, and
    // nothing of a connection it has ended is left.
    private Task MasterWaitsForAllAsync() =>
        Eventually.HoldsAsync(() => (ConnectionProbe.Count(Master), Silence.ArmedTimers) == (Cursors, Cursors),
            () => $"The master has {ConnectionProbe.Count(Master)} connections, waits for a byte on {Silence.ArmedTimers} and holds changes for {Cursors} children.");

    private async Task<Peer> ConnectAsync()
    {
        var peer = await Peer.ConnectAsync(Master.ListenUri!);
        _peers.Add(peer);
        return peer;
    }

    private T Read<T>(Func<T> read)
    {
        lock (Master.Parts!.Delivery.Writes)
        {
            return read();
        }
    }
}
