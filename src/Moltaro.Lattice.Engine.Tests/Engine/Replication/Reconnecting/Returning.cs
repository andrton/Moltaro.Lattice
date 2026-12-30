using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// The children of the tests of a reconnect: how they open, and what those tests expect of a child that is away and of
// one that came back. The rows of the status are those of the guide on replication.
internal static class Returning
{
    // Its pauses are short, so that a child on the clock of the machine soon tries again. Its SlowPeerTimeout lies beyond
    // the bound: a request that ends within the bound did not end because its time was up.
    public static LatticeDatabaseOptions ChildOptions(Uri address, TimeSpan? shortest = null, TimeSpan? longest = null,
        TimeSpan? openTimeout = null, TimeSpan? synchronization = null, Action<LatticeOperationId>? submitting = null, long? memoryLimit = null,
        TimeSpan? reloadRead = null) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = address,
            OpenTimeout = openTimeout ?? Bound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
            SynchronizationTimeout = synchronization ?? Bound,
            ShortestReconnectPause = shortest ?? TimeSpan.FromMilliseconds(10),
            LongestReconnectPause = longest ?? TimeSpan.FromMilliseconds(50),
            OperationSubmitting = submitting,
            MemoryLimit = memoryLimit,
            ReloadReadTimeout = reloadRead ?? new LatticeDatabaseOptions().ReloadReadTimeout,
        };

    public static Task<EngineDatabase> OpenChildAsync(ReturningLink link, EngineTestInputs? inputs = null, TimeSpan? synchronization = null,
        Action<LatticeOperationId>? submitting = null) =>
        ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, synchronization: synchronization, submitting: submitting), inputs ?? new EngineTestInputs());

    // For a child beside nodes on clocks of the test: its attempts to come back and the pauses between them run on the time of
    // the machine, so that it comes back by itself. Nothing else of it does.
    public static EngineTestInputs ReturningByItself() => new() { DeliveryTime = TimeProvider.System };

    // It keeps what a lost child lacks, and waits for a child's Hello, for longer than any test takes.
    public static Task<EngineDatabase> OpenMasterAsync(EngineTestInputs? inputs = null) =>
        DeliveryMaster.OpenAsync(timeout: ReplicationNodes.BeyondTheBound, inputs: inputs);

    // Another master, which holds nothing and has a history of its own. It serves a database of another name, or one with
    // the other schema given, or differs in nothing else. Its clock stands still, as those of the children that meet it do.
    public static Task<EngineDatabase> OpenStrangerAsync(string difference, LatticeSchema otherSchema) => ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
    {
        DatabaseName = difference == "name" ? "another" : TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = difference == "schema" ? otherSchema : PieceSchema.Schema,
        ListenUri = LoopbackAddresses.NextListenUri(),
    }, new EngineTestInputs { Time = new StillTime() });

    public static Task<LatticeWriteResult> InsertAsync(EngineDatabase node, long key, CancellationToken token = default) =>
        node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8), token).AsTask();

    // The same instance has come back over the connection of the number given and follows its master again.
    public static async Task<LinkPass> BackAsync(EngineDatabase child, ReturningLink link, int pass)
    {
        var next = await link.PassAsync(pass);
        await Eventually.HoldsAsync(() => IsIn(child, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None),
            () => $"The child connected again and does not follow its master: {Describe(child)}.");
        return next;
    }

    // As above, from the position it had: nothing of the database was sent to it a second time.
    public static async Task<LinkPass> ResumedAsync(EngineDatabase child, ReturningLink link, int pass = 2)
    {
        var next = await BackAsync(child, link, pass);
        Assert.DoesNotContain(next.FromMaster, frame => frame.Kind is FrameKindEnum.Schema or FrameKindEnum.Blocks);
        return next;
    }

    // The same instance follows its master and is at the position, whichever way it came there.
    public static Task FollowsAtAsync(EngineDatabase child, LatticePosition position) =>
        Eventually.HoldsAsync(() => FollowsAt(child, position), () => $"The child does not follow its master at {position}: {Describe(child)}.");

    public static bool FollowsAt(EngineDatabase child, LatticePosition position) =>
        IsIn(child, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None) && child.GetLocalStatus().Position == position;

    // The child is away for the reason given and says so.
    public static Task AwayAsync(EngineDatabase child, LatticeStatusReasonEnum reason) =>
        Eventually.HoldsAsync(() => IsIn(child, LatticeConnectionStateEnum.Disconnected, reason),
            () => $"The child is not Ready and Disconnected for {reason}: {Describe(child)}.");

    // The row of a child without its master, for the reason given: it answers reads from the last state it applied, here
    // the piece of the key held, refuses writes and lock requests, and goes on waiting for the position.
    public static async Task ExpectAwayAsync(EngineDatabase child, LatticeStatusReasonEnum reason, long held, Task waiting)
    {
        await AwayAsync(child, reason);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(held));
        await ErrorAsync(InsertAsync(child, 1_000), LatticeErrorEnum.Unavailable);
        await ErrorAsync(child.Locks.AcquireExclusiveAsync("away").AsTask(), LatticeErrorEnum.Unavailable);
        Assert.False(waiting.IsCompleted, "A wait for a position ended while the child had no master.");
    }

    // The sequences of the transactions the master sent over the connection, each of one frame, in their order.
    public static ulong[] TransactionsOf(LinkPass pass) =>
        [.. pass.FromMaster.Where(frame => frame.Kind == FrameKindEnum.Transaction).Select(TransactionPayload.SequenceOf)];

    // The child gives its master up because it hears nothing of it for as long as it waits for a sign of life, and stays
    // away. The silence is the clock of that wait.
    public static async Task GiveUpAsync(ReturningLink link, ControlledTime silence)
    {
        await Eventually.HoldsAsync(() => silence.HasTimerDueIn(MasterSilence.DefaultTimeout), "The child does not wait for its master.");
        link.Refusing = true;
        silence.Advance(MasterSilence.DefaultTimeout);
        silence.DeliverDueTimers();
    }

    // The master knows that the child applied the position. The link sees the child say so before the master does, so the
    // child then asks for a lock: the master takes in what came before a request before it answers it.
    public static async Task AcknowledgedAsync(EngineDatabase child, LinkPass pass, LatticePosition position)
    {
        await Eventually.HoldsAsync(() => pass.FromChild.Any(frame => frame.Kind == FrameKindEnum.Applied && TransactionPayload.AppliedOf(frame) >= position.Sequence),
            () => $"The child did not acknowledge the change {position.Sequence}.");
        await AnsweredAsync(child);
    }

    // The master took in what the child sent before it asked for this lock, and that its load is applied if it has just
    // opened: a child says so before it asks for anything.
    public static async Task AnsweredAsync(ILatticeDatabase child)
    {
        await using var answered = await child.Locks.AcquireExclusiveAsync("answered").AsTask().WaitAsync(Bound);
    }

    public static LatticePosition Ahead(LatticePosition position, ulong by) => new(position.History, position.Leadership, position.Sequence + by);

    public static long[] KeysOf(EngineDatabase node) => [.. node.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order()];

    // The master learned that its connections ended; it runs so many.
    public static Task MasterServesAsync(EngineDatabase master, int children) => ChildSilence.MasterServesAsync(master, children);

    public static string Describe(EngineDatabase child)
    {
        var status = child.GetLocalStatus();
        return $"{status.State}, {status.Connection}, {status.Reason}";
    }

    public static bool IsIn(EngineDatabase child, LatticeConnectionStateEnum connection, LatticeStatusReasonEnum reason)
    {
        var status = child.GetLocalStatus();
        return status.State == LatticeDatabaseStateEnum.Ready && status.Connection == connection && status.Reason == reason;
    }
}
