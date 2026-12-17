using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// One write or write batch a child forwards to its master, from the call that made it to its reply
// (Forwarder). PendingRequests protects queue order, take, delivery evidence and
// deadlines under one lock. A delayed cancellation can only withdraw a linked
// call that still has no correlation id.
// The outcome is set once. Its continuations always run asynchronously.
//
// The identity of a unique index a refusal names is that of the index within one entity type
// (Replication.Forwarding.ForwardEncoding): of the write, or for a batch of the member the refusal names in
// LatticeException.OperationIndex, which a master always sets for a batch; so the call keeps the entity type of
// the write or of each member, and checks the member a refusal of a batch names against them (Resolve).
internal sealed class ForwardedCall
{
    private TaskCompletionSource<ForwardedReply> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationToken _token;
    private CancellationTokenRegistration _registration;
    private StrongBox<ForwardedCall?>? _withdrawal;

    // Null marks a delete. The type or ordered type array is immutable so
    // Resolve can validate a reply even if the connection ends concurrently.
    private readonly object? _types;

    private readonly long _typeBytes;

    // Only the terminal owner reads and clears these keys. A sender can hold
    // the call after it has an outcome, but needs only its request then.
    private object? _attempted;

    public ForwardedCall(OutgoingMessage request, LatticeEntityType? entityType, object? attempted, ChildSender sender, UpdateReplies? updates)
    {
        Request = request;
        _types = entityType;
        _attempted = attempted;
        Sender = sender;
        CommandCount = updates?.Count ?? 0;
        OnlyUpdates = updates?.OnlyUpdates ?? false;
    }

    public ForwardedCall(OutgoingMessage request, LatticeEntityType?[] memberTypes, object?[]? attempted, ChildSender sender, UpdateReplies? updates)
    {
        Request = request;
        _types = memberTypes;
        _typeBytes = MemoryBudget.ArrayBytes<LatticeEntityType?>(memberTypes.Length);
        _attempted = attempted;
        Sender = sender;
        CommandCount = updates?.Count ?? 0;
        OnlyUpdates = updates?.OnlyUpdates ?? false;
    }

    public LatticeOperationId OperationId { get; init; }

    public bool IsStatus { get; init; }

    // Before admission the caller still owns both reservations.
    public void Abandon()
    {
        Request = null!;
        _attempted = null;
    }

    // The encoded body stays charged until the last of the send and the reply
    // has settled. Drop it then, even if a loop still holds the call on its stack.
    public OutgoingMessage Request { get; private set; }

    // Where the deadline of the call starts on the clock of delivery: its queue, or the time of its call when it
    // waited before its queue (WaitedFrom).
    public long QueuedAt { get; set; }

    // Only the lock messages already admitted at this call's queue position precede it.
    public long PrecedingLocks { get; set; }

    // For a delete that waited for the reserve of its child: the time of its call, so that its one deadline covers
    // that wait and its queue (PendingRequests.TryQueue); null for a call that waited for nothing.
    public long? WaitedFrom { get; set; }

    public bool MayHaveArrived { get; set; }

    // A single delete that holds the reserve for one delete of its child, which it gives back with its request.
    public DeleteReserve? Reserve { get; set; }

    // What the request holds until it is released: the whole body, the bytes it holds and the roots of a batch it refers
    // to, whose charge it took from the builder of the batch (Forwarder.WriteBatchAsync), and for a batch the arrays of
    // those references and of the member types.
    public long RequestBytes => Request.BodyLength + Request.ReferenceBytes + _typeBytes;

    public long RequestCharge => RequestBytes + HeldEstimate;

    // For the inspection of the tests: the arrays charged beside the body, while the request is not released.
    public void ReportHeld(List<HeldArray> held)
    {
        if (Request is not { } request)
        {
            return;
        }

        request.ReportReferences(held);
        if (_types is LatticeEntityType?[] types)
        {
            held.Add(new HeldArray(nameof(ForwardedCall), typeof(LatticeEntityType), types.Length));
        }
    }

    // A status request has no write estimate held by its caller, nor has a delete that holds the reserve. The
    // pending call itself keeps that charge through cancellation after take.
    private long HeldEstimate
    {
        get
        {
            if (IsStatus)
            {
                return BatchInputCharge.PerUnitBytes;
            }

            return Reserve is null ? 0 : BatchInputCharge.WriteBytes(0);
        }
    }

    public void ReleaseRequest(MemoryBudget budget)
    {
        var length = RequestCharge;
        var reserve = Reserve;
        Request = null!;
        Reserve = null;
        budget.Release(length);
        reserve?.Return();
    }

    // Reply validation needs only these two values. An UpdateReplies would
    // retain the caller's completion, and through it a refused key.
    public int CommandCount { get; }
    public bool OnlyUpdates { get; }

    // The id of the request on its connection, which the sender gives it when it takes it.
    public ulong CorrelationId { get; set; }

    public ChildSender Sender { get; }

    public ForwardedCall? Previous { get; set; }
    public ForwardedCall? Next { get; set; }

    // Taken before admission. Only the terminal owner may detach the source,
    // before setting its result, so even a retained sender drops the reply.
    public Task<ForwardedReply> Outcome => _outcome.Task;

    // The sender checks the token again before linking the call. A callback that runs
    // synchronously here cannot decide an outcome for a call that is not yet admitted.
    public void WithdrawOn(CancellationToken token)
    {
        if (token.CanBeCanceled)
        {
            _token = token;
            // A caller can keep another registration on this token, and through
            // it the state of callbacks already run. Give ours a link we can cut.
            _withdrawal = new StrongBox<ForwardedCall?>(this);
            _registration = token.UnsafeRegister(static value =>
            {
                var withdrawal = (StrongBox<ForwardedCall?>)value!;
                var call = Volatile.Read(ref withdrawal.Value);
                call?.Sender.Withdraw(call);
            }, _withdrawal);
        }
    }

    // Unlike disposal, this never waits for a callback that may itself need the queue lock.
    public void Unregister()
    {
        if (_withdrawal is { } withdrawal)
        {
            Volatile.Write(ref withdrawal.Value, null);
            _registration.Unregister();
            _registration = default;
        }
    }

    // Validate the member number for every batch refusal. For a unique refusal,
    // also verify that the operation can take a value of the named unique index.
    // Nothing here consumes a key or assumes this reply wins over a timeout.
    public string? Resolve(in ForwardedReply reply)
    {
        if (reply.Refusal is not { } refusal)
        {
            return null;
        }

        LatticeEntityType? entityType;
        if (_types is LatticeEntityType?[] members)
        {
            if (refusal.OperationIndex is { } place)
            {
                if ((uint)place >= (uint)members.Length)
                {
                    throw Protocol.Invalid($"The master refused a forwarded write batch of {members.Length} members with {refusal.Error} and named the member {place}, which it does not have.");
                }

                entityType = members[place];
            }
            else if (reply.IndexId is not null)
            {
                throw Protocol.Invalid($"The master refused a forwarded write batch of {members.Length} members for a unique index and named no member.");
            }
            else
            {
                return null;
            }
        }
        else
        {
            entityType = (LatticeEntityType?)_types;
        }

        if (reply.IndexId is not { } id)
        {
            return null;
        }

        if (entityType is null)
        {
            throw Protocol.Invalid("The master refused a delete for a unique index.");
        }

        return ForwardEncoding.NameIndex(id, entityType);
    }

    // Only the winner of the decision in PendingRequests gets here. Complete
    // with the one key named by this refusal, releasing all others first.
    public void Answer(in ForwardedReply reply, string? indexName)
    {
        var attempted = _attempted;
        var outcome = Detach();
        if (indexName is null)
        {
            outcome.SetResult(reply);
            return;
        }

        var refusal = reply.Refusal!;
        var key = attempted is object?[] keys ? keys[refusal.OperationIndex!.Value] : attempted;
        outcome.SetResult(reply with
        {
            Refusal = new LatticeException(refusal.Error, refusal.Message)
            {
                OperationId = OperationId,
                Limit = refusal.Limit,
                OperationIndex = refusal.OperationIndex,
                CommittedPosition = refusal.CommittedPosition,
                IndexName = indexName,
                AttemptedKey = key,
            },
        });
    }

    private TaskCompletionSource<ForwardedReply> Detach()
    {
        var outcome = _outcome;
        _outcome = null!;
        _attempted = null;
        return outcome;
    }

    public void Fail(Exception failure)
    {
        var outcome = Detach();
        if (failure is LatticeException exception)
        {
            exception.OperationId = OperationId;
        }

        if (failure is OperationCanceledException)
        {
            outcome.SetCanceled(_token);
        }
        else
        {
            outcome.SetException(failure);
        }
    }

    // Under the queue lock. A marked close or fault wins over cancellation,
    // even when a delayed callback, loss or expiry triggered the decision.
    public Exception? QueueRefusal(InstanceLifecycle lifecycle, bool ended, bool expired)
    {
        var cancelled = _token.IsCancellationRequested;
        var state = lifecycle.Read();
        if (state.IsClosed)
        {
            return new LatticeException(LatticeErrorEnum.Unavailable, "This child closed before sending the write. It was not executed.");
        }

        if (state.IsFaulted)
        {
            return new LatticeException(LatticeErrorEnum.Unavailable, "This child faulted before sending the write. It was not executed.");
        }

        if (cancelled)
        {
            return new OperationCanceledException(_token);
        }

        if (state.IsLost || ended)
        {
            return NotExecuted();
        }

        return expired
            ? new LatticeException(LatticeErrorEnum.Unavailable, "The write expired in the child's queue. It was not executed.")
            : null;
    }

    public static LatticeException NotExecuted() =>
        new(LatticeErrorEnum.Unavailable, "The connection to the master ended. The write was not executed.");

    public static LatticeException Unknown() =>
        new(LatticeErrorEnum.IndeterminateOutcome, "The master may have received the write. Check its outcome before submitting another write.");
}
