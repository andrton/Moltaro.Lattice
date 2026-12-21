using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// A master of MarkedRoot holding the record "code", on an operation clock and a delivery clock of its own, and a
// peer made by hand (LoadedPeer) that has loaded it. It counts the request frames the master takes and sends status
// requests, each a whole request in one frame whose body ends after its kind (ForwardPayload.Status).
internal sealed class ReplyNodes : IAsyncDisposable
{
    public static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(10);

    private static readonly byte[] StatusBody = [ForwardPayload.Status];

    private readonly StrongBox<int> _accepted;

    private ReplyNodes(EngineDatabase master, LoadedPeer peer, ControlledTime operations, ControlledTime delivery, StrongBox<int> accepted)
    {
        Master = master;
        Peer = peer;
        Operations = operations;
        Delivery = delivery;
        _accepted = accepted;
    }

    public EngineDatabase Master { get; }

    public LoadedPeer Peer { get; }

    public ControlledTime Operations { get; }

    public ControlledTime Delivery { get; }

    // The request frames the master has taken.
    public int Accepted => Volatile.Read(ref _accepted.Value);

    // The reading of the master pauses: a timer due in SlowPeerTimeout on the operation clock, which the tests do not
    // move while they wait for it, as the pause for a piece arms one (RequestReceiver.WaitForPieceAsync).
    public bool Paused => Operations.HasTimerDueIn(SlowPeerTimeout);

    public static async Task<ReplyNodes> OpenAsync(Func<CancellationToken, ValueTask>? beforeReplyDrain = null, Action? beforeSend = null)
    {
        var operations = new ControlledTime();
        var delivery = new ControlledTime();
        var accepted = new StrongBox<int>();
        var master = await LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = MarkedRoot.Schema,
            ListenUri = MasterAndChild.Loopback,
            SlowPeerTimeout = SlowPeerTimeout,
            // A limit that a held array can fill (LoadRoom).
            MemoryLimit = 16L * InstanceBudget.Segment,
        }, new EngineTestInputs
        {
            OperationTime = operations,
            DeliveryTime = delivery,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref accepted.Value),
            BeforeMasterReplyDrain = beforeReplyDrain,
            BeforeMasterSend = beforeSend is null ? null : (_, _) =>
            {
                beforeSend();
                return ValueTask.CompletedTask;
            },
        });

        try
        {
            var handshake = await Handshake.RecordSettledAsync(master);
            var peer = await LoadedPeer.ConnectAsync(master, handshake);
            return new ReplyNodes(master, peer, operations, delivery, accepted);
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // Moves both clocks, and delivers the timers due on them.
    public void Advance(TimeSpan by)
    {
        Move(by);
        DeliverDueTimers();
    }

    public void Move(TimeSpan by)
    {
        Operations.Advance(by);
        Delivery.Advance(by);
    }

    public void DeliverDueTimers()
    {
        Operations.DeliverDueTimers();
        Delivery.DeliverDueTimers();
    }

    // Sends the status requests of the ids from the first, in one send.
    public Task SendStatusRequestsAsync(ulong firstId, int count) =>
        Peer.Peer.SendBytesAsync(StatusRequests(firstId, count), count);

    // Sends the status requests of the ids from the first, a thousand in each send, until all are sent or the
    // connection ends.
    public async Task FloodAsync(ulong firstId, long count)
    {
        const int PerSend = 1024;

        try
        {
            for (var sent = 0L; sent < count; sent += PerSend)
            {
                var requests = (int)Math.Min(PerSend, count - sent);
                await SendStatusRequestsAsync(firstId + (ulong)sent, requests);
            }
        }
        catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException)
        {
            // The master ended the connection.
        }
    }

    // The bytes of the frames of the reply to the status request of the id, which the peer sends and reads.
    public async Task<int> ReplySizeAsync(ulong id)
    {
        await SendStatusRequestsAsync(id, 1);
        var frames = await Peer.Peer.ReceiveUntilAsync(frame => EndsTheReply(frame, id));
        return frames.Where(frame => frame.Kind == ForwardPayload.WriteReply).Sum(frame => frame.Bytes.Length);
    }

    public static bool EndsTheReply(WireFrame frame, ulong id) =>
        frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == id && frame.EndsABody;

    public async ValueTask DisposeAsync()
    {
        Peer.Dispose();
        await Master.DisposeAsync();
    }

    private byte[] StatusRequests(ulong firstId, int count)
    {
        var bytes = new List<byte>();
        var sequence = Peer.Peer.NextStreamSequence;

        for (var index = 0; index < count; index++)
        {
            var frame = Peer.RequestFrames(firstId + (ulong)index, StatusBody, firstSequence: sequence + (ulong)index).Single();
            bytes.AddRange(frame.Bytes);
        }

        return [.. bytes];
    }
}
