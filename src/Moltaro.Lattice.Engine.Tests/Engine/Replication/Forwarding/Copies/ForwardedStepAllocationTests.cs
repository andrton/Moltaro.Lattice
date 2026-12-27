using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Loading;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// What the steps of a forwarded write allocate beside its data. At many callers the slowest writes are those that meet a
// garbage collection, so a hundred bytes more for each write show there. A whole write scatters by more than that, as its
// loops wait more or less often, so each step runs on the thread of the test alone and its figure is exact: the median of
// its runs, since a run can meet the work of another thread.
[Collection<ManagedAllocationCollection>]
public sealed class ForwardedStepAllocationTests
{
    private const string Optimized = "The figures belong to the optimized build that ships; a Debug build allocates more on its asynchronous paths.";

    // 1,736 bytes on .NET 10, the call and its wait together. A copy of the reply kept over the wait takes 176 more, and so
    // does a second asynchronous method around it.
    private const long MostBytesOfWaitingCall = 1_800;

    // 1,408 bytes: the states of the catch-up, of the receive of a transaction and of that of a frame.
    private const long MostBytesOfWaitForTransaction = 1_460;

    // 504 bytes. The request itself lies in the receive buffer.
    private const long MostBytesOfRequest = 560;

    private const int Runs = 1_001;

    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_forwarded_write_that_waits_for_its_application_has_allocated_at_most_1800_bytes()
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
        AssertAtMost(MostBytesOfWaitingCall, figures, "A forwarded write that waits for its application");
    }

    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_child_that_begins_to_wait_for_a_transaction_allocates_at_most_1460_bytes()
    {
        using var arena = new Arena(new ArenaOptions { MemoryLimit = RootArena.DefaultMemoryLimit }, new MemoryBudget());
        var schema = PieceSchema.Schema;
        var type = schema.EntityTypes.Single(entity => entity.Name == "Piece");
        var (changes, _, _, clock) = DetachedReceiver.Create(arena, schema, type, new Lock(), () => Assert.Fail("No publication fault was expected."));
        var lifecycle = ReadyLifecycle.Of(this);
        var budget = new MemoryBudget();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint).WaitAsync(Bound);
        using var masterSocket = await listener.AcceptSocketAsync().WaitAsync(Bound);
        using var master = new FrameConnection(masterSocket, new MemoryBudget());
        using var connection = new FrameConnection(socket, budget);
        var link = new MasterLink(connection, default, Bound, TimeProvider.System, budget, beforeRead: null);
        var forwarder = new Forwarder(clock, lifecycle, Bound, Bound, budget, testInputs: null);

        var figures = new long[Runs];
        for (var run = 0; run < Runs; run++)
        {
            var follower = new Follower(link, new LoadEndBody(CaptureStart: 0, Readiness: 1, Roots: 0, Generation: 1), forwarder, lifecycle, clock,
                changes, new Suspensions(), budget, Options(), inputs: null);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var catchingUp = follower.CatchUpAsync(CancellationToken.None);
            figures[run] = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.False(catchingUp.IsCompleted);

            // A frame ends the wait: a cancelled receive would cost the socket of some systems an operation of its own.
            master.Add(FrameKindEnum.Closed, 0, ReadOnlySpan<byte>.Empty);
            await master.SendAsync(CancellationToken.None);
            var end = await Assert.ThrowsAsync<LatticeException>(() => catchingUp.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, end.Error);
        }

        AssertAtMost(MostBytesOfWaitForTransaction, figures, "A child that begins to wait for a transaction");
    }

    [Fact(Skip = Optimized, SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_master_executes_a_forwarded_write_and_records_its_reply_with_at_most_560_bytes()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var stored = master.Set("Piece");
        await stored.InsertAsync(PieceSchema.RecordOf(stored.EntityType, 1, 8, data: 0));

        var parts = master.Parts!;
        var writes = new ForwardedWrites(parts.Coordinator, ReadyLifecycle.Of(this), parts.Tables, parts.Arena,
            (Moltaro.Lattice.Engine.Locks.AdvisoryLocks)master.Locks, parts.Clock);
        var replies = new RecordedReplies(parts.Delivery, master.Budget);
        var locks = LockPeer.Connect(master);

        // No request waits, so nothing touches the line of memory or the link.
        using var pause = new ReadingPause(TimeProvider.System, Bound, () => Assert.Fail("The reading paused."));
        using var receiver = new RequestReceiver(writes, new BlockImport(parts.Arena, descriptors: parts.Tables.MostDescriptors), replies, null!, null!,
            pause, Bound, locks, () => { }, inputs: null);

        var figures = new long[Runs];
        for (var write = 0; write < Runs; write++)
        {
            var frame = RequestOf(master, correlationId: (ulong)write + 1);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var accepting = receiver.AcceptAsync(frame, null!, CancellationToken.None, CancellationToken.None);
            figures[write] = GC.GetAllocatedBytesForCurrentThread() - before;

            await accepting;
            await Eventually.HoldsAsync(() => replies.HasReplies, "The master recorded no reply.");
            Assert.True(replies.TryTake(out var reply));
            Assert.Null(reply.Refusal);
            Assert.True(reply.Result.Changed);
            replies.Release(reply);
        }

        locks.End();
        AssertAtMost(MostBytesOfRequest, figures, "A master that executes a forwarded write");
    }

    private static void AssertAtMost(long bound, long[] figures, string step)
    {
        var figure = figures.Order().ElementAt(figures.Length / 2);
        TestContext.Current.TestOutputHelper?.WriteLine($"{step} allocated {figure} bytes, {figures.Min()} to {figures.Max()}.");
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

    // The one frame of a request as a child sends it: a replace that changes the piece.
    private static ReceivedFrame RequestOf(EngineDatabase master, ulong correlationId)
    {
        var id = new LatticeOperationId(master.Parts!.Clock.History, master.Parts.Coordinator.Generation, Guid.NewGuid());
        var request = new OutgoingMessage();
        ForwardEncoding.WriteRequestHead(request, id);
        RequestEncoding.Write(request, PiecesOf(master), WriteKindEnum.Replace, Key, ValuesOf((int)correlationId + 1), null, null, null);
        request.Complete();
        ForwardEncoding.WriteTimeLeft(request, Bound);

        var payload = new byte[request.FrameLength(0)];
        request.CopyFrame(0, payload);
        var header = new FrameHeader { Kind = FrameKindEnum.WriteRequest, Flags = Protocol.EndsABody, CorrelationId = correlationId };
        return new ReceivedFrame(header, payload);
    }
}
