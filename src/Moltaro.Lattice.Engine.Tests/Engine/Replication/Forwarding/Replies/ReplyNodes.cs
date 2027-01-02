using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// A master of MarkedRoot holding the record "code", on an operation clock and a delivery clock of its own, and a
// peer made by hand (LoadedPeer) that has loaded it and said so. It counts the request frames the master takes and
// the replies that have left the master, and sends status requests, each a whole request in one frame whose body
// ends after its kind (ForwardPayload.Status).
internal sealed class ReplyNodes : IAsyncDisposable
{
    public static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(10);

    // The default, named so that a test can move the clocks past it.
    public static readonly TimeSpan OperationRetention = TimeSpan.FromMinutes(15);

    // The receive buffer of the peer: on Linux left to the system, which grows a buffer it was not given rather than
    // drop what arrives. Replies are small segments, each charged to the buffer with its overhead: a fixed one filled
    // before the master's send waited, and the peer's kernel pruned it, dropping the master's segments and the
    // acknowledgements in them, so that the peer's requests crawled. Elsewhere LoopbackLink.ReceiveBuffer.
    private static readonly int? PeerReceiveBuffer = OperatingSystem.IsLinux() ? null : LoopbackLink.ReceiveBuffer;

    // The shortest frame of a reply to a status request: the header, then the kind, the operation ID and the state
    // (ForwardEncoding.WriteStatus), then the check.
    public const int ShortestStatusReplyFrame = WireFrame.HeaderSize + 1 + ForwardEncoding.IdLength + 1 + Protocol.CheckSize;

    private static readonly byte[] StatusBody = [ForwardPayload.Status];

    private readonly StrongBox<int> _accepted;

    private readonly SentReplies _sent;

    // The bytes of the ring of what the master retired, read with Unconnected.
    private readonly long _unconnectedRing;

    private ReplyNodes(EngineDatabase master, LoadedPeer peer, ControlledTime operations, ControlledTime delivery, StrongBox<int> accepted,
        SentReplies sent, HeldMemory unconnected)
    {
        Master = master;
        Peer = peer;
        Operations = operations;
        Delivery = delivery;
        _accepted = accepted;
        _sent = sent;
        Unconnected = unconnected.Charged;
        _unconnectedRing = RetiredRingBytes(unconnected);
    }

    public EngineDatabase Master { get; }

    // The charge of the budget of the master before the peer connected, once the child that supplied the Hello had
    // gone (Handshake.RecordSettledAsync).
    public long Unconnected { get; }

    public LoadedPeer Peer { get; }

    public ControlledTime Operations { get; }

    public ControlledTime Delivery { get; }

    // The request frames the master has taken.
    public int Accepted => Volatile.Read(ref _accepted.Value);

    // The replies of the requests the master has taken that have not certainly left it: read in that order, it is
    // never more than the master held at the first read.
    public long Held
    {
        get
        {
            var accepted = Accepted;
            return accepted - _sent.Count;
        }
    }

    // The reading of the master pauses: a timer due in SlowPeerTimeout on the operation clock, which the tests do not
    // move while they wait for it, as every pause arms one (Replication.ReadingPause).
    public bool Paused => Operations.HasTimerDueIn(SlowPeerTimeout);

    // MemoryOnly, or Durable on the store given.
    public static async Task<ReplyNodes> OpenAsync(Func<CancellationToken, ValueTask>? beforeReplyDrain = null, Action? beforeSend = null,
        ControlledProvider? store = null, Action? beforeReplyRecord = null)
    {
        var operations = new ControlledTime();
        var delivery = new ControlledTime();
        var accepted = new StrongBox<int>();
        var sent = new SentReplies();
        var master = await LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = store is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
            PersistenceProvider = store,
            // Longer than a test moves the clock while it holds the store.
            PersistenceAttemptTimeout = ReplicationNodes.BeyondTheBound,
            Schema = MarkedRoot.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            SlowPeerTimeout = SlowPeerTimeout,
            OperationRetention = OperationRetention,
            // A limit that a held array can fill (LoadRoom).
            MemoryLimit = 16L * InstanceBudget.Segment,
        }, new EngineTestInputs
        {
            // Apart: a request runs out of time while the peer that reads no reply does not grow too slow.
            OperationTime = operations,
            DeliveryTime = delivery,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref accepted.Value),
            BeforeMasterReplyDrain = beforeReplyDrain,
            BeforeReplyRecord = beforeReplyRecord,
            BeforeMasterSend = (unsent, _) =>
            {
                sent.BeforeSend(unsent);
                beforeSend?.Invoke();
                return ValueTask.CompletedTask;
            },
        });

        LoadedPeer? peer = null;
        try
        {
            var handshake = await Handshake.RecordSettledAsync(master);
            var unconnected = master.InspectHeld();
            peer = await LoadedPeer.ConnectAsync(master, handshake, PeerReceiveBuffer);
            await peer.ConfirmLoadAsync(master);
            return new ReplyNodes(master, peer, operations, delivery, accepted, sent, unconnected);
        }
        catch
        {
            peer?.Dispose();
            await master.DisposeAsync().AsTask().WaitAsync(TestWait.Bound);
            throw;
        }
    }

    // The socket sends of the master begun, each part of a send that waited included.
    public long Sends => _sent.Sends;

    // Until the reading of the master pauses and a send of the master waits for the peer, which reads nothing meanwhile.
    public Task SendWaitsAsync() =>
        Eventually.HoldsAsync(SendWaits(), "No send of the master waited for the peer while the reading of the master paused.");

    // A look, true once the reading of the master pauses and the same send waits at ten looks in a row: one that waits
    // only until the sockets have moved some bytes goes on.
    public Func<bool> SendWaits()
    {
        var sends = 0L;
        var looks = 0;
        return () =>
        {
            var before = sends;
            sends = Sends;
            looks = ConnectionProbe.AnyPauseGrows(Master) && sends == before ? looks + 1 : 0;
            return looks == 10;
        };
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

    // Once the connection of the peer has ended and the room a test filled is given back, the master charges what it did
    // before the peer connected, beside the growth of the ring of what is retired, which keeps the length of its peak
    // while it is empty (Engine.Protection.RetiredMemory). The clocks move past OperationRetention and maintenance
    // retires the outcomes of the requests: that states that they go, where counting them in would accept whatever the
    // table of outcomes holds.
    public Task BackToUnconnectedAsync()
    {
        Advance(OperationRetention + (2 * WriteCoordinator.GenerationDuration));
        HeldMemory held = default;

        // A turn retires at most a page of outcomes (OperationReceipts).
        return Eventually.HoldsAsync(
            () =>
            {
                Master.TryRunMaintenanceTurn();
                held = Master.InspectHeld();
                return held.Charged == Unconnected + RetiredRingBytes(held) - _unconnectedRing;
            },
            () => $"The master charged {held.Charged} bytes once the connection had ended and the outcomes of the requests were retired, where it "
                + $"charged {Unconnected} before the peer connected and the ring of what is retired grew by {RetiredRingBytes(held) - _unconnectedRing}.");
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

    // The bytes of the body of the reply to the status request of the id, which the peer sends and reads.
    public async Task<int> ReplyBodyAsync(ulong id)
    {
        await SendStatusRequestsAsync(id, 1);
        var frames = await Peer.Peer.ReceiveUntilAsync(frame => EndsTheReply(frame, id));
        return ForwardPayload.BodyOf([.. frames.Where(frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == id)]).Length;
    }

    public static bool EndsTheReply(WireFrame frame, ulong id) =>
        frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == id && frame.EndsABody;

    // How many frames of at least frameBytes each a master cannot all hand to the peer while it reads nothing, so that
    // one of its sends waits. On Linux, one more than the largest send buffer of tcp_wmem and the largest receive buffer
    // of tcp_rmem hold: the most the system grows the master's buffer and the peer's to, as the peer reads a burst or
    // as replies arrive once its buffer is full. Elsewhere, the count given (measured on Windows).
    public static int FramesBeyondTheBuffers(int frameBytes, int elsewhere) =>
        OperatingSystem.IsLinux() ? (int)(((long)Largest("tcp_wmem") + Largest("tcp_rmem")) / frameBytes) + 1 : elsewhere;

    public async ValueTask DisposeAsync()
    {
        Peer.Dispose();
        await Master.DisposeAsync().AsTask().WaitAsync(TestWait.Bound);
    }

    private static long RetiredRingBytes(HeldMemory held) =>
        held.Arrays.Where(array => array.Owner == "RetiredQueue").Sum(HeldInventory.ArrayBytes);

    // The third value of the setting of Linux, its largest size, read from the machine because it may be raised there.
    private static int Largest(string setting) =>
        int.Parse(File.ReadAllText($"/proc/sys/net/ipv4/{setting}").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[2], CultureInfo.InvariantCulture);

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

    // The replies in the sends of the master that a later send followed, which have left it. A send begins at the
    // start of the buffer of frames to send (FrameConnection.SendAsync), whose frames are whole; a socket send that
    // continues a send the socket took in part begins inside it.
    private sealed class SentReplies
    {
        private long _count;

        private long _sends;

        // Written by the sending task alone.
        private long _inLastSend;

        public long Count => Interlocked.Read(ref _count);

        // The socket sends begun.
        public long Sends => Interlocked.Read(ref _sends);

        public void BeforeSend(ReadOnlyMemory<byte> unsent)
        {
            Interlocked.Increment(ref _sends);
            if (!MemoryMarshal.TryGetArray(unsent, out var bytes) || bytes.Offset != 0)
            {
                return;
            }

            Interlocked.Add(ref _count, _inLastSend);
            _inLastSend = WireFrame.TakeAll(unsent.Span).Count(frame => frame.Kind == ForwardPayload.WriteReply && frame.EndsABody);
        }
    }
}
