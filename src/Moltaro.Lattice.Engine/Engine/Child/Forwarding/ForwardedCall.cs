using System.Runtime.CompilerServices;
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
    private readonly TaskCompletionSource<ForwardedReply> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationToken _token;
    private CancellationTokenRegistration _registration;
    private StrongBox<ForwardedCall?>? _withdrawal;

    // The entity type of one write; null for a batch.
    private readonly LatticeEntityType? _entityType;

    // The entity types of the members of a batch, in their order; null for one write.
    private readonly LatticeEntityType[]? _memberTypes;

    public ForwardedCall(OutgoingMessage request, LatticeEntityType entityType, ChildSender sender, UpdateReplies? updates)
    {
        Request = request;
        _entityType = entityType;
        Sender = sender;
        Updates = updates;
    }

    // The call of a write batch, with the entity types of its members, in their order.
    public ForwardedCall(OutgoingMessage request, LatticeEntityType[] memberTypes, ChildSender sender, UpdateReplies? updates)
    {
        Request = request;
        _memberTypes = memberTypes;
        Sender = sender;
        Updates = updates;
    }

    // The encoded body stays charged until the last of the send and the reply
    // has settled. Drop it then, even if a loop still holds the call on its stack.
    public OutgoingMessage Request { get; private set; }

    public long QueuedAt { get; set; }
    public bool MayHaveArrived { get; set; }

    public void ReleaseRequest(MemoryBudget budget)
    {
        var length = Request.BodyLength;
        Request = null!;
        budget.Release(length);
    }

    public UpdateReplies? Updates { get; }

    // The id of the request on its connection, which the sender gives it when it takes it.
    public ulong CorrelationId { get; set; }

    public ChildSender Sender { get; }

    public ForwardedCall? Previous { get; set; }
    public ForwardedCall? Next { get; set; }

    // The reply of the master, or the failure of the way to it.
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

    // The reply as the caller is given it (see the class): a refusal that names a unique index, with the name the
    // entity type of the write, or of the member of the batch the refusal names, gives its identity
    // (Replication.Forwarding.ForwardEncoding.NameIndex); every other reply as it is. ValidationFailed for a
    // refusal of a batch that names a member beyond it, whatever its error, or that names a unique index and no
    // member, and for a unique index the entity type does not declare: no master sends one.
    public ForwardedReply Resolve(in ForwardedReply reply)
    {
        if (reply.Refusal is not { } refusal)
        {
            return reply;
        }

        if (_memberTypes is { } members)
        {
            if (refusal.OperationIndex is { } place)
            {
                if ((uint)place >= (uint)members.Length)
                {
                    throw Protocol.Invalid($"The master refused a forwarded write batch of {members.Length} members with {refusal.Error} and named the member {place}, which it does not have.");
                }
            }
            else if (reply.IndexId is not null)
            {
                throw Protocol.Invalid($"The master refused a forwarded write batch of {members.Length} members for a unique index and named no member.");
            }
        }

        if (reply.IndexId is null)
        {
            return reply;
        }

        return ForwardEncoding.NameIndex(reply, _memberTypes is { } types ? types[refusal.OperationIndex!.Value] : _entityType!);
    }

    public void Answer(in ForwardedReply reply) => _outcome.SetResult(reply);

    public void Fail(Exception failure)
    {
        if (failure is OperationCanceledException)
        {
            _outcome.SetCanceled(_token);
        }
        else
        {
            _outcome.SetException(failure);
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
