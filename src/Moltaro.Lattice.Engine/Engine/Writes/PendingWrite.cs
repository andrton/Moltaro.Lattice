using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Writes;

// One admitted write, its queue links, prepared state and outcome. The write lock protects
// these until the outcome is decided. A write completed in its first hold gives its result
// directly. No task or registration escaped, so ResetAfterItsCall makes the record and its
// PreparedWrite available for reuse (docs/design/write-path.md, "What a write allocates").
//
// Otherwise the record takes the close barrier scope before unlocking and is never reused.
// The deciding thread delivers the outcome after unlocking and leaves the barrier last.
// LetGoOfInputs clears the inputs and prepared state before delivery because a caller may
// keep the ValueTask long after completion. Its source is this record. Scheduling a
// continuation can call a captured dispatcher synchronously (CompleteCall). A forwarded
// write has a reply in place of a local caller and never completes the value source.
//
// The record itself is the work item for withdrawal, so the thread that cancels never takes
// the lock of the writes. MemoryRefusal runs the wait for readers separately.
internal sealed class PendingWrite : IValueTaskSource<LatticeWriteResult>, IThreadPoolWorkItem
{
    private readonly WriteCoordinator _coordinator;

    private ManualResetValueTaskSourceCore<LatticeWriteResult> _completion;

    // The prepared state of the write it holds, made once and set by each preparation.
    private PreparedWrite? _record;

    // The scope of the write in the barrier of the close, once it waits (HoldScope); default before that
    // and once it has left the barrier (LeaveBarrier).
    private CloseBarrier.Scope _scope;

    public PendingWrite(WriteCoordinator coordinator)
    {
        _coordinator = coordinator;
        _completion.RunContinuationsAsynchronously = true;
    }

    // The entity of a single write; null and default for a write batch, whose entities are its members.
    public EntityTable Table { get; private set; } = null!;

    public WriteKindEnum Kind { get; private set; }

    public EntityKey Key { get; private set; }

    // The members of a write batch, in their order, and their entities as one set; null for a single write.
    public BatchMember[]? Members { get; private set; }

    // A single delete, as WriteSubmission.IsDelete.
    public bool IsDelete => Members is null && Kind == WriteKindEnum.Delete;

    public BatchEntities? Keys { get; private set; }

    // The values of a complete entity for an insert, a replace and an upsert; null for a delete, and for
    // a write a child forwarded, which brings its root instead (Forwarded).
    public object?[]? Values { get; private set; }

    public UpdateInput? Update { get; private set; }

    public LatticeOperationId OperationId { get; private set; }

    // The record of the outcomes of the commands of an update, shared with its receipt; its bits are made at the
    // first try of the write (WriteCoordinator.TryReserveEstimate).
    public UpdateBitmap Updates { get; set; }

    // Where a write a child forwarded came from and the root it brings (ForwardedOrigin); null for a write
    // made on this instance.
    public ForwardedOrigin? Forwarded { get; private set; }

    public ExpectedState? Expected { get; private set; }

    // The estimate an ordinary write reserved in the budget at its first preparation, released at its end
    // (WriteCoordinator.MarkCompleted); 0 when it reserved none. Under the lock of the writes.
    public long Estimate { get; set; }

    // The token of the call; for a forwarded write, none until its deadline is armed (ArmDeadline).
    public CancellationToken Token { get; private set; }

    // The number of its admission: the writes are admitted one at a time, in this order, under the lock
    // of the writes.
    public long Admission { get; private set; }

    public PendingWriteStateEnum State { get; set; }

    // The writes of the same entity just before and just after it in the chain of that entity: the
    // first of the chain has not completed — it is prepared and not published yet, deferred, or in
    // the resolution of a refusal of the arena — and the others wait behind it in the order of their
    // admission (PendingWriteStateEnum.Chained).
    public PendingWrite? EarlierOfEntity { get; set; }

    public PendingWrite? LaterOfEntity { get; set; }

    // The writes admitted just before and just after it among those that waited, of every entity, and
    // whether it is in that list: a write enters it when its call leaves the lock with the write not
    // completed, so the list holds the writes admitted and not completed that ever waited, in the order
    // of their admission (docs/design/write-path.md, "The refusal").
    public PendingWrite? Older { get; set; }

    public PendingWrite? Newer { get; set; }

    public bool IsWaiter { get; set; }

    // One link per entity while waiting. A single write needs no array.
    public WaitingEntities.Links EntityLinks;

    public WaitingEntities.Links[]? MemberLinks { get; set; }

    // The next write of the list it is in: the queue of the prepared writes, the deferred list, the list of
    // the writes that wait for another write, or the writes a hold of the lock has to start
    // (WriteCoordinator.StartReadyAndCommit).
    public PendingWrite? Next { get; set; }

    public PendingWrite? Previous { get; set; }

    // Only the coordinator under the write lock changes this queue in place.
    public WriteQueue Waiters;

    // While it waits for another write (PendingWriteStateEnum.WaitingForWrite): the one write it waits
    // for, which shares an entity with it or holds a value of a unique index it wants; null otherwise.
    public PendingWrite? Holder { get; set; }

    // The next write whose outcome a hold of the lock decided and gives after it.
    public PendingWrite? NextEnded { get; set; }

    // What the preparation made, from its end to the outcome.
    public PreparedWrite? Prepared { get; set; }

    // The registration of the cancellation of the token, for a write that waits with a token that can
    // be cancelled.
    public CancellationTokenRegistration Registration { get; set; }

    // Whether the switch of the tests was offered at a wait of its resolution, which it is at the first
    // only (MemoryRefusal.RunWaitSwitch).
    public bool Waited { get; set; }

    // Its outcome, decided under the lock and given after it: the result, or the failure.
    public LatticeWriteResult Outcome { get; set; }

    public Exception? Failure { get; set; }

    // The task of the call.
    public ValueTask<LatticeWriteResult> Task => new(this, _completion.Version);

    // Takes a write to hold.
    public void Begin(
        in WriteSubmission submission,
        LatticeOperationId id,
        UpdateBitmap updates,
        CancellationToken token,
        long admission)
    {
        OperationId = id;
        Updates = updates;
        Table = submission.Table!;
        Kind = submission.Kind;
        Key = submission.Key;
        Values = submission.Values;
        Forwarded = submission.Forwarded;
        Expected = submission.Expected;
        Token = token;
        Admission = admission;

        // ResetAfterItsCall cleared these references. Skip the write barriers for an ordinary write.
        if (submission.Members is { } members)
        {
            Members = members;
            Keys = submission.Keys;
        }
        else if (submission.Update is { } update)
        {
            Update = update;
        }
    }

    // Under the lock of the writes, when a forwarded write begins to wait for memory, once: its deadline becomes
    // its token, which withdraws it as the token of a call withdraws a write made here (WriteCoordinator.Withdraw).
    // Nothing for a write made here.
    public void ArmDeadline(TimeProvider time)
    {
        if (Forwarded is not { DeadlineArmed: false } forwarded)
        {
            return;
        }

        Token = forwarded.ArmDeadline(time);
        Registration = RegisterWithdrawal();
    }

    // Under the lock, before a try of its preparation: whether the write is withdrawn, by its token or, for a
    // forwarded write that waited, by its deadline on the operation clock, which has passed even when its timer
    // has not run yet, as a load is not given memory at the instant of its OpenTimeout.
    public bool IsWithdrawn(TimeProvider time) =>
        Token.IsCancellationRequested || (Forwarded is { DeadlineArmed: true } forwarded && forwarded.Deadline.Left(time) <= TimeSpan.Zero);

    // The cancellation of the token hands the withdrawal of the write to the thread pool; at once when the token
    // is cancelled already.
    public CancellationTokenRegistration RegisterWithdrawal() =>
        Token.UnsafeRegister(static state => ThreadPool.UnsafeQueueUserWorkItem((PendingWrite)state!, preferLocal: false), this);

    // Whether the other write changes an entity this one changes: for two single writes, whether they are
    // of the same entity, of the same entity type and with a key that the schema compares equal, so that
    // two spellings of a String key compared without case are one entity (Entities.PrimaryKeys.KeysEqual);
    // for a write batch, by the set of its entities (Entities.BatchEntities).
    public bool SharesEntityWith(PendingWrite other)
    {
        if (Keys is { } keys)
        {
            if (other.Keys is not { } theirs)
            {
                return keys.Contains((other.Table, other.Key));
            }

            // Each entity of the smaller set is looked up in the larger.
            return keys.Count <= theirs.Count ? theirs.Overlaps(keys) : keys.Overlaps(theirs);
        }

        if (other.Keys is { } otherKeys)
        {
            return otherKeys.Contains((Table, Key));
        }

        return ReferenceEquals(Table, other.Table) && Table.Keys.KeysEqual(Key, other.Key);
    }

    // The record of the prepared state of the write, made once for the record and set by each preparation
    // (WriteExecutor): the change of a write is written into it where it lies (PreparedWrite.WriteChange).
    public PreparedWrite Record => _record ?? NewRecord();

    // The record of a write that has none yet: apart from Record, so that what every preparation calls stays
    // small enough to be inlined.
    private PreparedWrite NewRecord() => _record = new PreparedWrite(this);

    // A successful write that advances the position without changing an entity.
    public PreparedWrite PrepareNoChange()
    {
        var record = Record;

        record.SetNoChange();

        return record;
    }

    // Once the write has its outcome decided: lets go of what the caller gave, its entity and its key, its
    // values, its members and the set of their entities, and of its prepared state with the changes it
    // names (PreparedWrite.LetGo), so that the record keeps nothing of the caller alive, whoever still
    // holds it: the task of the call, the group that published the write, or the record kept for the next
    // write. Nothing reads them after the outcome: the write is in no list or chain of the coordinator any
    // more, the group that published it is not read again, and its end has started what waited for it
    // (WriteCoordinator.MarkCompleted).
    // What is read after it stays: the token, which the registration of a cancellation and a withdrawal
    // may still read, the origin of a forwarded write, which the outcome is given to, the
    // registration and the outcome. Inlined, so that a write published in the hold of its call makes no
    // call for it (ResetAfterItsCall): left out of line, it is a call of its own on every such write (JIT
    // listing at full optimization).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void LetGoOfInputs()
    {
        Table = null!;
        Key = default;
        Values = null;
        Update = null;
        Updates = default;
        Members = null;
        Keys = null;
        Prepared = null;
        _record?.LetGo();
    }

    // Ends a write that was prepared and published in the hold of its call, for the next write: it lets
    // go of its inputs (LetGoOfInputs), and clears the rest of what the write set, its token, its origin,
    // its state, its outcome; no list, chain, registration or task was
    // ever given it, so its links are null and its value source was never read (docs/design/write-path.md, "What a
    // write allocates").
    public void ResetAfterItsCall()
    {
        LetGoOfInputs();
        Token = default;
        Forwarded = null;
        Expected = null;
        State = default;
        Failure = null;
    }

    // Under the lock of the writes, before another thread can give the write its outcome: takes over the
    // scope its call entered the barrier of the close with, and clears it there, so that only this record
    // leaves the barrier for the write (LeaveBarrier).
    public void HoldScope(ref CloseBarrier.Scope scope)
    {
        _scope = scope;
        scope = default;
    }

    // After the outcome is given, on the thread that gave it: the write leaves the barrier of the close,
    // and the scope is cleared, so that it is left once.
    public void LeaveBarrier()
    {
        var scope = _scope;

        _scope = default;
        scope.Dispose();
    }

    // Under the lock, for a write whose caller is told that the outcome is unknown: what forwarded it belongs to those who
    // tell it (ToldGroup), so that no later outcome is a second reply.
    public void LetGoOfOrigin() => Forwarded = null;

    public void CompleteCall() => CompleteCall(Failure);

    // beforeFailure is for the tests of the engine (EngineTestInputs.BeforeToldAnswer).
    public void CompleteCall(Exception? failure, Action? beforeFailure = null)
    {
        var wasPending = _completion.GetStatus(_completion.Version) == ValueTaskSourceStatus.Pending;
        try
        {
            if (failure is null)
            {
                _completion.SetResult(Outcome);
            }
            else
            {
                beforeFailure?.Invoke();
                _completion.SetException(failure);
            }
        }
        catch (Exception) when (wasPending)
        {
            // Mostly the outcome is stored by now: a dispatcher can enqueue the continuation and then throw, so retrying could
            // run it twice. One that could not be stored, for want of memory, leaves this caller without an answer. Neither may
            // keep this write in the barrier of the close, nor the writes behind it from their outcomes.
        }
    }

    public LatticeWriteResult GetResult(short token) => _completion.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _completion.OnCompleted(continuation, state, token, flags);

    public void Execute() => _coordinator.Withdraw(this);
}
