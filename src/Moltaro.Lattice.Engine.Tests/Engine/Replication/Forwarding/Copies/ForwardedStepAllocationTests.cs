using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Loading;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// What the steps of a forwarded write allocate beside its data. At many callers the slowest writes are those that meet a
// garbage collection, so a hundred bytes more for each write show there. A whole write scatters by more than that, as its
// loops wait more or less often. So the steps of the child are counted on the thread of the test, by the median of their
// runs, and the master by what every other thread allocates, by the lower quarter of its windows.
[Collection<ManagedAllocationCollection>]
public sealed class ForwardedStepAllocationTests
{
    private const string Optimized = "The figures belong to the optimized build that ships; a Debug build allocates more on its asynchronous paths.";

    // 1,216 bytes on .NET 10, 1,248 on a loaded machine. A copy of the result kept over the wait for its application takes 64
    // more, one of the whole reply 176.
    private const long MostBytesOfCall = 1_264;

    // 1,912 bytes, the call and its wait together, also on a loaded machine.
    private const long MostBytesOfWaitingCall = 1_940;

    // 976 bytes, with the state of the catch-up, which no forwarded write takes.
    private const long MostBytesOfWaitForTransaction = 1_016;

    // 1,353 to 1,368 bytes, the most on a loaded machine.
    private const long MostBytesOfMaster = 1_440;

    private const int Runs = 1_001;

    private const int Windows = 20;

    private const int WritesOfWindow = 256;

    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task The_call_of_a_forwarded_write_allocates_at_most_1264_bytes()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var stored = master.Set("Piece");
        await stored.InsertAsync(PieceSchema.RecordOf(stored.EntityType, 1, 8, data: 0));

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await child.WaitForPositionAsync(master.Position, Bound);
        var pieces = child.Set("Piece");
        var versions = new[] { Version(pieces, count: 1), Version(pieces, count: 2) };

        // The call returns once the request is queued, with the state that waits for the reply.
        var figures = new long[Runs];
        for (var write = 0; write < Runs; write++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var written = pieces.ReplaceAsync(versions[write % 2]);
            figures[write] = GC.GetAllocatedBytesForCurrentThread() - before;
            await written;
        }

        AssertAtMost(MostBytesOfCall, Median(figures), "The call of a forwarded write");
    }

    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_forwarded_write_that_waits_for_its_application_has_allocated_at_most_1940_bytes()
    {
        await using var master = await PieceSchema.OpenAsync();
        var lifecycle = ReadyLifecycle.Of(this);
        var clock = new PositionClock(history: 1, lifecycle);
        var budget = new MemoryBudget();
        var pending = new PendingRequests(Options(), lifecycle, clock, budget, inputs: null);

        // No loop runs and nothing touches a link. The reply is there when the call is queued, so that the call goes on to
        // the wait for its application on this thread.
        var inputs = new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
                call.Answer(new ForwardedReply(new LatticeWriteResult(clock.At(clock.Sequence + 1), changed: true), Refusal: null, IndexId: null), indexName: null),
        };
        var forwarder = new Forwarder(clock, lifecycle, Bound, Bound, budget, inputs);
        forwarder.Attach(new ChildSender(null!, pending, null));

        var figures = new long[Runs];
        for (var write = 0; write < Runs; write++)
        {
            var values = ValuesOf(count: write);
            var id = new LatticeOperationId(1, 1, Guid.NewGuid());

            var before = GC.GetAllocatedBytesForCurrentThread();
            var written = forwarder.WriteAsync(PiecesOf(master), WriteKindEnum.Replace, Key, values, null, null, id, null, CancellationToken.None);
            figures[write] = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.False(written.IsCompleted);
            clock.Publish(clock.Sequence + 1);
            clock.Wake();
            await written;
        }

        await pending.DisposeTimerAsync();
        AssertAtMost(MostBytesOfWaitingCall, Median(figures), "A forwarded write that waits for its application");
    }

    // It holds the states of a receive, of a transaction and of its frame, which a child makes for each wait of its stream.
    // The catch-up of a load is the way to them on the thread of the test. It counts from the first read of the socket: the
    // reading and the start of the sender, which come before it, are made once for a load.
    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_child_allocates_at_most_1016_bytes_to_begin_a_wait_for_a_transaction()
    {
        using var arena = new Arena(new ArenaOptions { MemoryLimit = RootArena.DefaultMemoryLimit }, new MemoryBudget());
        var schema = PieceSchema.Schema;
        var type = schema.EntityTypes.Single(entity => entity.Name == "Piece");
        var (changes, _, _, clock) = DetachedReceiver.Create(arena, schema, type, new Lock(), () => Assert.Fail("No publication fault was expected."));
        var lifecycle = ReadyLifecycle.Of(this);
        var budget = new MemoryBudget();
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(() => listener.Start(1));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await SystemPort.AskAsync(() => socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint)).WaitAsync(Bound);
        using var masterSocket = await listener.AcceptSocketAsync().WaitAsync(Bound);
        using var master = new FrameConnection(masterSocket, new MemoryBudget());
        using var connection = new FrameConnection(socket, budget);

        // One sign of life goes out when a catch-up begins, and no other falls due during the test.
        var hello = default(HelloBody) with { HeartbeatIntervalMilliseconds = (int)ReplicationNodes.BeyondTheBound.TotalMilliseconds };
        long before = 0;
        var link = new MasterLink(connection, hello, Bound, TimeProvider.System, budget, beforeRead: () => before = GC.GetAllocatedBytesForCurrentThread());
        var forwarder = new Forwarder(clock, lifecycle, Bound, Bound, budget, testInputs: null);

        var figures = new long[Runs];
        for (var run = 0; run < Runs; run++)
        {
            var follower = new Follower(link, new LoadEndBody(CaptureStart: 0, Readiness: 1, Roots: 0, Generation: 1), forwarder, lifecycle, clock,
                changes, new Suspensions(), budget, Options(), inputs: null, CancellationToken.None);

            var catchingUp = follower.CatchUpAsync(CancellationToken.None);
            figures[run] = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.False(catchingUp.IsCompleted);

            // A frame ends the wait: a cancelled receive would cost the socket of some systems an operation of its own.
            master.Add(FrameKindEnum.Closed, 0, ReadOnlySpan<byte>.Empty);
            await master.SendAsync(CancellationToken.None);
            var end = await Assert.ThrowsAsync<LatticeException>(() => catchingUp.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, end.Error);
            await follower.AbandonAsync();
        }

        AssertAtMost(MostBytesOfWaitForTransaction, Median(figures), "The begin of a wait for a transaction");
    }

    // The child is the thread of the test, which allocates nothing here, so the rest of the process is the master: it
    // receives the request with the acknowledgement of the write before, writes, replies and sends the transaction.
    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task The_whole_side_of_a_master_allocates_at_most_1440_bytes_for_a_forwarded_write()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var stored = master.Set("Piece");
        await stored.InsertAsync(PieceSchema.RecordOf(stored.EntityType, 1, 8, data: 0));
        var handshake = await Handshake.RecordSettledAsync(master);

        using var child = new BlockingChild(master.ListenUri!, handshake.Hello);
        var applied = LoadEndBody.Read(child.Receive(FrameKindEnum.LoadEnd)).Readiness;

        var figures = new long[Windows];
        var write = 0UL;
        for (var window = 0; window < Windows; window++)
        {
            var requests = Enumerable.Range(0, WritesOfWindow).Select(_ => AcknowledgedRequest(master, applied++, ++write)).ToArray();

            var before = AllocatedByOthers();
            foreach (var request in requests)
            {
                child.Send(request);
                child.Receive(FrameKindEnum.WriteReply);
                child.Receive(FrameKindEnum.Transaction);
            }

            figures[window] = (AllocatedByOthers() - before) / WritesOfWindow;
        }

        // The lower quarter: on a busy computer the loops of the master wait more often in some windows, which costs up to 170
        // bytes, and now and then less often in one.
        AssertAtMost(MostBytesOfMaster, figures.Order().ElementAt(Windows / 4), "The side of a master of a forwarded write");
    }

    private static long AllocatedByOthers() => GC.GetTotalAllocatedBytes(precise: true) - GC.GetAllocatedBytesForCurrentThread();

    // An Applied and the next request in one send, as a child sends them that has more to forward. The Hello was the first
    // frame of the stream.
    private static byte[] AcknowledgedRequest(EngineDatabase master, ulong applied, ulong write) =>
        [.. Peer.AppliedFrame(applied, streamSequence: 2 * write).Bytes, .. RequestOf(master, write, streamSequence: (2 * write) + 1).Bytes];

    private static long Median(long[] figures) => figures.Order().ElementAt(figures.Length / 2);

    private static void AssertAtMost(long bound, long figure, string step)
    {
        TestContext.Current.TestOutputHelper?.WriteLine($"{step} allocated {figure} bytes.");
        Assert.True(figure <= bound, $"{step} allocated {figure} bytes, where {bound} are its bound.");
    }

    private static EntityKey Key => EntityKey.OfInteger(LatticeFieldTypeEnum.Int64, 1);

    // No timer of a queue falls due during a test, whose calls nobody sends.
    private static LatticeDatabaseOptions Options() => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
        PeerSilenceTimeout = ReplicationNodes.BeyondTheBound,
    };

    private static EntityTable PiecesOf(EngineDatabase database) =>
        database.Parts!.Tables.InSchemaOrder.Single(table => table.EntityType.Name == "Piece");

    // The values of the piece in the order of its fields, without data.
    private static object?[] ValuesOf(int count) => [1L, "nnnnnnnn", null, Array.Empty<byte>(), count];

    private static LatticeRecord Version(ILatticeSet set, int count)
    {
        var record = PieceSchema.RecordOf(set.EntityType, 1, 8, data: 0);
        record["Count"] = count;
        return record;
    }

    // The one frame of a request as a child sends it: a replace that changes the piece.
    private static WireFrame RequestOf(EngineDatabase master, ulong correlationId, ulong streamSequence)
    {
        var id = new LatticeOperationId(master.Parts!.Clock.History, master.Parts.Coordinator.Generation, Guid.NewGuid());
        var request = new OutgoingMessage();
        ForwardEncoding.WriteRequestHead(request, id);
        RequestEncoding.Write(request, PiecesOf(master), WriteKindEnum.Replace, Key, ValuesOf((int)correlationId + 1), null, null, null);
        request.Complete();
        ForwardEncoding.WriteTimeLeft(request, Bound);

        var payload = new byte[request.FrameLength(0)];
        request.CopyFrame(0, payload);
        return WireFrame.Make(FrameKindEnum.WriteRequest, Protocol.EndsABody, correlationId, streamSequence, payload);
    }
}
