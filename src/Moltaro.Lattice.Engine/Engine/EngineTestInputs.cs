using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Maintenance;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine;

// What a test of the engine gives an instance besides its options (exception X3,
// docs/work/exceptions.md), through EngineDatabase.Create(options, inputs). A test sets only what it
// needs; each member left at its default is what an instance made by Create(options) uses, so an instance made
// without inputs pays nothing for them.
internal sealed class EngineTestInputs
{
    // What the clocks a test does not name stand on once it names one without Time.
    private StillTime? _still;

    // The options of the arena, so that a test can bound the arena to a few segments. When they are
    // given they are the options of the arena, and LatticeDatabaseOptions.MemoryLimit is not read;
    // EngineCounters.MemoryLimit reports the limit in force. Tests of a small arena use these; tests of
    // the option use the public open. Null: the arena takes its limit from the options of the database.
    public ArenaOptions? Arena { get; init; }

    // The allocator through which the arena obtains and returns its native memory, so that a test can
    // count every native byte the database obtained and returned. Null: NativeAllocator itself.
    public NativeAllocator? Allocator { get; init; }

    // The seed with which the primary indexes and the text table compute every hash, so that a test can
    // build keys that share one hash under one seed and show them spread under another, and give a child
    // another seed than its master. Null: the instance draws its own.
    public ulong? IndexSeed { get; init; }

    // The persistence step of the commit stage, so that a test can hold a commit until it releases it
    // (IPersistence). Null: the persistence of MemoryOnly, which completes at once.
    public IPersistence? Persistence { get; init; }

    // The random half of the leadership number, asked for once at each open of a Durable master
    // (ILatticePersistenceProvider.OpenAsync), so that a test can name it, and give two masters the same one. Null: drawn
    // at each open.
    public Func<uint>? LeadershipNonce { get; init; }

    // Seed the durable reservation counter after replay so a small fixture can
    // exercise exhaustion of stored root IDs without synthesizing the journal.
    public long? InitialStoredRootId { get; init; }

    // The clock of the whole instance. Each clock named below is that of its part alone, for a test that needs it apart.
    // A test that names any clock leaves none on the time of the machine, which would end something the test did not mean
    // once the machine is busy: a clock it does not name follows Time, and without Time it stands still. A part that has to
    // run on the time of the machine is given TimeProvider.System by name. An instance whose test names none runs on it.
    // Three waits take no clock and always run on the time of the machine: the worker of the maintenance between two passes,
    // which DisableBackgroundMaintenance stops, the pause of the listener after a failed accept, and that of ReadEpochs
    // between two looks.
    public TimeProvider? Time { get; init; }

    // The master's UTC admission clock and monotonic timeout clock, also of the time a forwarded write has
    // left: its arrival and the timer of its deadline.
    public TimeProvider? OperationTime { get => ClockOf(field); init => field = Named(value); }

    // The clock of the leadership check of a Durable master, of its wait for the store and of the pauses
    // between its attempts, so that a test can step through them.
    public TimeProvider? LeadershipTime { get => ClockOf(field); init => field = Named(value); }

    // Outside locks, each time a caller on a Durable master begins to wait for the turn of its store, so that a test
    // knows the wait has begun before it moves a clock: the wait's bound counts from no later than this call.
    public Action? WaitingForTurn { get; init; }

    // On the thread that makes the call, before each call in the turn of the store begins, outside locks: a test holds a call
    // that has not begun when its attempt ends.
    public Action? BeforeStoreCall { get; init; }

    // Outside locks, each time a Durable master is about to end its store, after a fault and at its close: a test fails that
    // end there.
    public Action? BeforeStoreEnds { get; init; }

    // The source of the timestamps a read takes for its time limit, in ticks of Stopwatch, so that a test
    // decides how much time a step spends inside the engine, and when, without the clock of the machine and
    // without waiting (Entities.ReadSettings). It is called on the thread of the read, inside the step, and
    // must neither wait nor call the database. Null: Stopwatch.GetTimestamp.
    public Func<long>? ReadTimestamps { get; init; }

    // The monotonic clock and timers of pending position waits. A test can advance time while delaying
    // timer delivery, independently of the publishing thread.
    public TimeProvider? PositionWaitTime { get => ClockOf(field); init => field = Named(value); }

    // The clock of pending delivery, master sends, durable open, shutdown, the open of a child (its load and catch-up
    // included), forwarding on a child, and its attempts to reach its master with the pauses between them, in an open and
    // after a loss.
    public TimeProvider? DeliveryTime { get => ClockOf(field); init => field = Named(value); }

    // Independent of write and delivery deadlines. Controls idle sends on a
    // master and the waits of a ready child for bytes.
    public TimeProvider? SilenceTime { get => ClockOf(field); init => field = Named(value); }

    // The other direction, apart from SilenceTime so that a test can move one and count its timers alone: the signs of
    // life of a ready child, and the wait of its master for its next byte.
    public TimeProvider? ChildSilenceTime { get => ClockOf(field); init => field = Named(value); }

    // Outside locks, after a socket read on a ready child and before consuming
    // the bytes. A test can delay the receive continuation past the deadline: that time does not count.
    public Func<CancellationToken, ValueTask>? BeforeChildReceiveCompletion { get; init; }

    // Outside locks, on a child after its handshake, before each socket read of what its master sends: in the load,
    // the catch-up and once ready. Any timer of that wait is armed before this call, and the wait counts from before
    // it, so a test that moves the clock after it moves it within the wait: the exact ticks of the tests rely on that.
    public Action? BeforeChildSocketRead { get; init; }

    // Outside locks, on a ready child, once its receive deadline has ended the posted receive and before the reader
    // decides whether bytes arrived; given the child's socket, so that a test can make bytes wait in it.
    public Func<Socket, ValueTask>? BeforeChildReceiveDecision { get; init; }

    // Outside locks, on the connection of a ready child on a master, once the deadline of its silence has ended the posted
    // receive and before the master decides whether bytes arrived; given the socket of the master, so that a test can make
    // bytes wait in it.
    public Func<Socket, ValueTask>? BeforeMasterReceiveDecision { get; init; }

    // Outside locks, after freezing delivery evidence at receive expiry and
    // before notifying callers or cancelling either loop.
    public Action<CancellationToken>? AfterMasterTimeout { get; init; }

    // After the master builds its storage and before it publishes Ready, outside locks.
    public Action? BeforeMasterReady { get; init; }

    // In place of asynchronous DNS resolution, so a test can hold a listener lookup
    // until the opening deadline expires or the caller cancels.
    public Func<string, CancellationToken, Task<IPAddress[]>>? ResolveListenHostAsync { get; init; }

    // A socket the test has bound at the port of ListenUri, which the master takes and listens on in
    // place of binding its own, so that no other socket can take the port between the test and the master.
    // Null: the master listens at the addresses of ListenUri.
    public Socket? Listener { get; init; }

    // Outside locks, each time a master given a name of several addresses has bound the first address it can, with the
    // port it has there, and before it binds the others: a test can take that port at another address.
    public Action<int>? AfterFirstListenAddress { get; init; }

    // Outside locks, on a connection a master accepted, before each socket read for the Hello of the node, once its wait
    // counts: a clock that a test moves after this call moves within that wait.
    public Action? BeforeHelloRead { get; init; }

    // Outside locks, on a connection a master accepted, once the deadline of the Hello has ended the posted receive and
    // before the master decides whether bytes arrived; given the socket, so that a test can make bytes wait in it.
    public Func<Socket, ValueTask>? BeforeHelloDecision { get; init; }

    // The limit of open descriptors a master compares its accepted sockets with, null for no limit, in place of what the
    // system says of the process (Children.DescriptorLimit).
    public Func<long?>? DescriptorLimit { get; init; }

    // Outside locks, on the task that accepts, once for each socket a master accepted and before it serves it: the number
    // of the descriptor of the socket, in place of its handle.
    public Func<Socket, long>? DescriptorNumber { get; init; }

    // Before a child begins to read as one that follows, outside the state lock. The sender of one that has loaded runs.
    public Action? BeforeChildFollowing { get; init; }

    // Outside all locks, just before deciding admission of each socket send on a
    // following child, including the unsent suffix after a successful short count.
    public Action<ReadOnlyMemory<byte>>? BeforeChildSendAdmission { get; init; }

    // In place of a single admitted socket send. A test can send a prefix or
    // withhold completion after the peer already received the bytes.
    public Func<Socket, ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>>? ChildSocketSend { get; init; }

    // Outside all locks, in place of each receive that a connection of a master, or of a child to its master, waits for, from
    // the Hello on. Not in place of the one that looks whether the peer has ended, which never waits (PeerHasEnded).
    // A test can let one wait without the socket and end it as the system can.
    public Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>>? SocketReceive { get; init; }

    // After validation and before deciding on a reply or Closed (id zero),
    // outside all locks. The follower still owns its receive buffers.
    public Action<ulong>? BeforeChildEvidenceDecision { get; init; }

    // In the caller after a confirmed commit, before waiting for local application.
    public Action? BeforeChildApplicationWait { get; init; }

    // Outside the suspension lock, once the follower has registered a pending
    // wait for permission to apply the complete transaction it received.
    public Action? AfterChildApplicationSuspended { get; init; }

    // Outside all locks, after arming the deadline and before a master sends the given
    // bytes. A test can stall a send until the connection resets or its deadline expires.
    public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? BeforeMasterSend { get; init; }

    // The monotonic clock for collection capacity eligibility.
    public TimeProvider? MaintenanceTimeProvider { get => ClockOf(field); init => field = Named(value); }

    // Invoked outside the state lock after Closed becomes visible and before close notifies the
    // position waiters. Tests can hold the notification to observe operations at that boundary.
    public Action? AfterCloseStatePublication { get; init; }

    // Invoked once close finds a protected reader that is still present after the
    // admitted operations and network have ended, immediately before waiting for that reader.
    public Action? BeforeCloseReadWait { get; init; }

    // A test can inject a failure during the final drain, just before the empty
    // retirement queue releases its backing array and the associated budget charge.
    public Action? BeforeCloseRetiredTrim { get; init; }

    // Under Writes, observes the count, reservation and capacity of the empty retirement
    // queue just before the look after a publication trims it.
    public Action<int, int, int>? BeforePublishedRetiredTrim { get; init; }

    // Invoked with a maintenance attempt counted by the close barrier, after observing Ready
    // and before trying the lock of the writes. Tests can hold an attempt that close may overtake.
    public Action? BeforeMaintenanceWrites { get; init; }

    // Under Writes, immediately before a missing destination page is allocated during text migration.
    public Action? BeforeTextMigrationPageAllocation { get; init; }

    // Under Writes, just before allocating the first automatic root reclamation cursor.
    public Action? BeforeRootReclamationAllocation { get; init; }

    // Under Writes, before a full root from a load or transaction would grow the list of prepared
    // changes. A test can fail this allocation and inspect the resources the rollback must return.
    public Action<int, uint, Arena, RootTable>? BeforeReceivedRootListGrowth { get; init; }

    // Lets a test drive the ordinary bounded turn without the background cadence, and start each
    // checkpoint of a Durable master itself (EngineDatabase.CheckpointAsync) without the worker that
    // starts them on their triggers. A close then saves nothing to the base either: what the journal holds
    // stays there for the next open to replay.
    public bool DisableBackgroundMaintenance { get; init; }

    // Invoked after Ready, outside the writes lock and close barrier, before the cadence waits.
    public Action<CancellationToken>? BeforeMaintenanceWait { get; init; }

    // Under Writes after a real change in automatic reclamation, before leaving the turn.
    public Action? AfterMaintenanceMutation { get; init; }

    // Under Writes at the retirement handoff after a replacement becomes visible.
    // Tests can simulate a violated reservation without overwriting live entries.
    public Action<RetiredKindEnum>? BeforeRetirement { get; init; }

    public Action<Type>? BeforeArrayRetirement { get; init; }

    // Invoked with the completed sample outside the writes lock and close barrier.
    public Action<MaintenanceTurnSample>? ObserveMaintenanceTurn { get; init; }

    // Invoked after the fault is marked under the lock of the writes and that lock is released,
    // before the database finishes marking the fault and notifying position waiters.
    public Action? BeforeFaultNotification { get; init; }

    // Bounds the number of real pages in tests of the address limit. Null uses the production
    // limit. A full page has the production number and representation of slots.
    public int? RootPageLimit { get; init; }

    // Tests observe this after preparation has rolled back and the follower is pausing, outside
    // the writes lock. ReceivedFrames counts frames already consumed from the transaction.
    public Action<ChildPressureSample>? ObserveChildPressure { get; init; }

    // The pause of a ready child between two attempts at a change its memory cannot hold, in place
    // of the paced pauses of the transport, so that a test can tell a wake by a free from a retry.
    public TimeSpan? ChildRetryPause { get; init; }

    // The follower has marked the child without a master and has yet to drain
    // the queue. The sender can also drain it. A test that needs a write still
    // queued holds the sender separately at BeforeChildSendAdmission.
    public Action? AfterMasterLost { get; init; }

    // On a child that loads the database again, on the task that does it and outside every lock: invoked at each step, so that
    // a test can hold the child there.
    public Action<ReloadStepEnum>? AtReloadStep { get; init; }

    // The clock of the time for which the reads of a child wait while it loads the database again
    // (LatticeDatabaseOptions.ReloadReadTimeout), so that a test moves it alone.
    public TimeProvider? ReloadReadTime { get => ClockOf(field); init => field = Named(value); }

    // For a child, on the thread of the call of a write: invoked when the memory of the child refuses a
    // reservation of the write, before the call is decided again with that refusal
    // (Child.Forwarding.Forwarder.RefusalForMemory). A test brings about another condition there, such as
    // the close of the child, to make it meet the refusal of the memory at one decision.
    public Action? BeforeChildMemoryRefusalDecision { get; init; }

    // Outside the sender lock, after the request has been charged but before the token is
    // registered. Tests can hold admission here or keep weak references to the request.
    public Action<ChildSender, ForwardedCall>? BeforeChildWriteAdmission { get; init; }

    // Outside Writes, before each admission attempt for a valid transaction frame, including
    // retries. Tests can hold budgeted backing this connection did not need until that frame.
    public Action<ulong, int>? BeforeChildTransactionFrame { get; init; }

    // Under Writes, before preparing an effect of a transaction, with its place, from 1. Tests align the return
    // of a real backing with the rollback of an already prepared transaction prefix.
    public Action<uint>? BeforeChildPreparationMember { get; init; }

    // On the receiving task, after a structurally valid forwarded frame has been
    // accepted and before its completed request, if any, is handed to the writer.
    public Action<RequestReceiver>? ObserveMasterRequestFrame { get; init; }

    // Outside locks, around registration of one fully decoded write or batch.
    // The test can end that particular connection on either side of the cutoff.
    public Action<Action>? BeforeForwardedRegistration { get; init; }

    public Action<bool, Action>? AfterForwardedRegistration { get; init; }

    // On a master, outside locks, on the thread that tells the outcome of a forwarded write: after the hold of the lock of
    // the writes that decided it, and before its reply is recorded. What does not come here: a success and the answer of a
    // repeat found in the store, which the hold itself records; what a group is told while its store does not confirm
    // (ToldGroup.Tell); and the refusal of a request that the closed barrier or the memory keeps out.
    public Action? BeforeForwardedReply { get; init; }

    // On a master, under the lock of the replies owed to one child, which is the last one taken, where its queue takes the
    // next one: a test fails the record there, as a queue that cannot grow does.
    public Action? BeforeReplyRecord { get; init; }

    // On a master, once a refusal, the result of a repeat or a status is recorded as a reply, and before the senders are woken
    // for it: a test fails that wake. Under the lock of the writes for a repeat found in the store, otherwise outside it. Not
    // for a success, whose publication wakes them.
    public Action? BeforeReplyWake { get; init; }

    // On a Durable master whose store does not confirm, outside the lock of the writes, before the answer of each write of a
    // group it has sent is built: a test fails that.
    public Action? BeforeToldRefusal { get; init; }

    // In the same group, for a write made on the master: before its caller is told, where the locks of that caller are given
    // what their release waits for (ToldGroup.Tell). A test fails that, as a set that cannot grow does.
    public Action? BeforeToldLocks { get; init; }

    // On the receiving task, outside all locks, before the delivery tail is given a sequence the child
    // acknowledged: once for each hold of the lock of the writes an acknowledgement takes.
    public Action<ulong>? BeforeMasterAcknowledgement { get; init; }

    // On the master sender, once per nonempty reply drain, outside the storage and
    // queue locks and before the first recorded reply can be taken.
    public Func<CancellationToken, ValueTask>? BeforeMasterReplyDrain { get; init; }

    // On the master, outside locks, once a lock request has its reply and before the reply is queued for
    // the sender; the reply is queued when the returned task completes.
    public Func<LockReply, ValueTask>? BeforeMasterLockReply { get; init; }

    // Outside locks, on the task of a master's connection, with the bytes of its load: once when its turn
    // comes, even behind an older load that waits for memory, and before each later attempt to reserve them.
    // A test counts the attempts.
    public Action<long>? BeforeChildLoadReservation { get; init; }

    // Outside locks, on the task of a master's connection, with the bytes of a piece of a forwarded request
    // that the connection could not hold: once when the piece joins the line of memory, and before each later
    // attempt to reserve it. A test counts the attempts.
    public Action<long>? BeforeForwardedPieceReservation { get; init; }

    // The most roots one save of a checkpoint holds, so that a test reaches the boundary of a batch
    // with a few roots. Null: the bound of Persistence.Checkpoint.
    public int? CheckpointBatchRoots { get; init; }

    // After a checkpoint has taken its position and the roots deleted before it, before it copies the
    // first root: a test writes there to change what the copy finds.
    public Func<CancellationToken, Task>? BeforeCheckpointCopy { get; init; }

    // After a checkpoint has copied the roots of the slots it found at its position, before it takes the
    // IDs of the roots deleted since: a test deletes there a root the copy has already taken.
    public Func<CancellationToken, Task>? BeforeCheckpointRemovals { get; init; }

    // The clock of the age that starts a checkpoint, of the pauses of its schedule and after a failed one, and of
    // the deadline of each of its attempts on the store: a read of the journal, a save, the move of the base.
    public TimeProvider? CheckpointTime { get => ClockOf(field); init => field = Named(value); }

    private TimeProvider? ClockOf(TimeProvider? part) => part ?? Time ?? _still;

    private TimeProvider? Named(TimeProvider? part)
    {
        if (part is not null)
        {
            _still ??= new StillTime();
        }

        return part;
    }
}
