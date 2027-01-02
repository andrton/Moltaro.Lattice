using System.Buffers;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// A forwarded request owns its input charge and memory deadline until publication,
// refusal or replay. It records the reply on its original connection even after loss, and only then lets go of that
// connection, which tells its child at the end that what has no reply did not run (Children.ChildConnection.FinishAsync).
// A joined attempt can outlive the input (docs/design/write-path.md).
internal sealed class ForwardedOrigin
{
    // What the request charged to the budget, 0 once it is released, and whether it charged anything: a request read in
    // place took no piece.
    private readonly MemoryBudget _budget;

    private readonly bool _tookPieces;

    private long _charged;

    // The timer of the deadline, from the first wait of the write for memory until the write ends; null before.
    private CancellationTokenSource? _deadline;

    // Neither a reply was recorded nor the connection reset.
    private bool _untold;

    public ForwardedOrigin(RecordedReplies replies, ulong correlationId, ReadOnlySequence<byte> root,
        MemoryBudget budget, long charged, long estimate, OperationIdentity operation, ForwardedDeadline deadline)
    {
        Replies = replies;
        CorrelationId = correlationId;
        Root = root;
        _budget = budget;
        _charged = charged;
        _tookPieces = charged != 0;
        Estimate = estimate;
        Operation = operation;
        Deadline = deadline;
    }

    public int? IndexId { get; set; }

    public OperationIdentity Operation { get; }

    public ForwardedAttemptGroup? Attempt { get; set; }

    private Task? _original;

    public void Observe(Task original) => _original = original;

    public long Estimate { get; private set; }

    // What the reply holds of the budget until it is sent, 0 for one that is uncharged.
    public long ReplyCharge { get; private set; }

    public ForwardedDeadline Deadline { get; }

    public bool DeadlineArmed => _deadline is not null;

    public RecordedReplies Replies { get; }

    public ulong CorrelationId { get; }

    // The root after its envelope: its layout version, its root payload and its values out of line
    // (Replication.Load.BlockImport); empty for a delete and for a batch.
    public ReadOnlySequence<byte> Root { get; private set; }

    // Once the request is registered, before its write is admitted, as a success is recorded where no charge can be refused:
    // the reply takes its bytes from what covers the write, its input charge or else its estimate, so that the request
    // takes no more of the budget for it. At a full budget it takes over the smaller input charge as it is, and the reply
    // of a request read in place, which has none, is uncharged.
    public void ReserveReply(int commands)
    {
        var bytes = RecordedReplies.ChargeOf(commands);
        if (_charged > bytes)
        {
            _charged -= bytes;
            ReplyCharge = bytes;
        }
        else if (_budget.TryReserveWithinLimit(bytes))
        {
            Estimate -= bytes;
            ReplyCharge = bytes;
        }
        else if (_tookPieces)
        {
            ReplyCharge = _charged;
            _charged = 0;
        }
        else
        {
            Replies.Owe();
        }
    }

    // Under the lock of the writes, once, when the write begins to wait for memory: the token its deadline
    // cancels.
    public CancellationToken ArmDeadline(TimeProvider time)
    {
        _deadline = Deadline.Arm(time);
        return _deadline.Token;
    }

    // Outside the lock of the writes, before the write leaves the barrier of the close: records the refusal of the write as
    // its reply (docs/design/write-path.md, "Forwarded writes") and lets go.
    public void Refuse(Exception exception)
    {
        Tell(exception);
        ReleaseInput();
    }

    // The write repeats one that stands: records the result of the first call as its reply, for which the caller wakes the
    // senders. A result that cannot be recorded leaves the child with an unknown outcome, which the caller then records as
    // the refusal, with the same charge (Refuse).
    public void Replay(in OperationAnswer answer)
    {
        try
        {
            Replies.Replay(CorrelationId, ReplyCharge, answer.Result, answer.Updates);
        }
        catch (Exception failure)
        {
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The master could not record the result of the write.", failure);
        }

        ReleaseInput();
    }

    // Outside the lock of the writes: records the failure as the one reply of the write. The write itself may go on, and
    // what the request holds, its registration that covers the locks of the connection too, stays until ReleaseInput. A
    // reply that cannot be recorded ends the connection at once: its end in order would say that the write did not run. It
    // does not fail, since others wait for their answers behind it.
    public void Tell(Exception exception)
    {
        try
        {
            var failure = RefusalOf(exception);
            Replies.Refuse(CorrelationId, ReplyCharge, failure, failure.IndexName is null ? null : IndexId);
        }
        catch (Exception)
        {
            EndUntold();
        }
    }

    // No reply takes over the charge of the one that could not be recorded.
    private void EndUntold()
    {
        try
        {
            Replies.Reset();
            _budget.Release(ReplyCharge);
        }
        catch (Exception)
        {
            // Until the master ends, the write stays registered (ReleaseInput), with its charges and that of its reply. The
            // advisory locks of its connection, which wait for it, stay held too.
            _untold = true;
        }
    }

    // The write has ended: what the request charged is released, once, and its deadline runs no more. Not after a reset that
    // failed as well: the write then stays registered, so that no end of the connection tells the child that it did not run.
    public void ReleaseInput()
    {
        if (_untold)
        {
            return;
        }

        Root = default;
        var charged = _charged;
        _charged = 0;
        _budget.Release(charged);
        _deadline?.Dispose();
        // An in-place delete has no input charge. Its registration is just
        // the reference on this origin and a count in the current group.
        Attempt?.ReleaseInput(_original, _tookPieces);
        _original = null;
        Attempt = null;
    }

    // The reply that refuses a forwarded write for the exception that refused it: a LatticeException as it is; the close of
    // the master and the deadline of the write, the only token it has, as Unavailable, not executed; any other, thrown
    // before the dispatch for a defect of the child's validation, as Unavailable with its message.
    public static LatticeException RefusalOf(Exception exception) => exception switch
    {
        LatticeException refusal => refusal,
        ObjectDisposedException => NotExecutedFailure.Because("The master was closing."),
        OperationCanceledException => DeadlinePassed(),
        _ => new LatticeException(LatticeErrorEnum.Unavailable, exception.Message),
    };

    // The refusal of a write the master waited for until half of the time its call had left.
    public static LatticeException DeadlinePassed() => new(LatticeErrorEnum.Unavailable,
        "The master could not start the write within half of the time its call had left, and did not execute it.");
}
