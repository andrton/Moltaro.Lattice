using System.Buffers;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// Where a write a child forwarded to this master came from, and what it brings in place of values
// (Children.ChildConnection): the replies of the child's connection and the correlation id of the
// request, so that the hold that publishes the write records its reply before its transaction is
// appended to the tail (Delivery.RecordedReplies, "The order that matters"); and the root of an insert,
// a replace or an upsert as the child sent it, in the load format, its last mutation 0 — empty for a
// delete and for a write batch, whose members bring their roots (BatchMember). The receiver has checked the
// root as a child checks a root of a load, and that its key is the key of the request; the write path places
// it when it prepares the write, with the sequence it publishes at as its last mutation. The root is the
// request's own memory and lives as long as this record.
//
// Memory. The record owns the pieces the body of the request was received in, charged to the budget of the
// master, and releases them once when the write ends (ReleaseInput): by the publication of a write that
// succeeded, before its reply can be sent (WriteExecutor), and by Refuse for a write that was refused. The
// estimate of the request is the write's, which the coordinator reserves at its first try
// (docs/design/storage-and-maintenance.md, "The memory budget").
//
// WriteCoordinator.Violation gives this record the index id before the
// write drops its inputs. The caller side of the connection resolves the
// name and the attempted key from the id and member number.
internal sealed class ForwardedOrigin
{
    // What the request charged to the budget, 0 once it is released.
    private readonly MemoryBudget _budget;

    private long _charged;

    // The timer of the deadline, from the first wait of the write for memory until the write ends; null before.
    private CancellationTokenSource? _deadline;

    public ForwardedOrigin(RecordedReplies replies, ulong correlationId, ReadOnlySequence<byte> root,
        MemoryBudget budget, long charged, long estimate, OperationIdentity operation, ForwardedDeadline deadline)
    {
        Replies = replies;
        CorrelationId = correlationId;
        Root = root;
        _budget = budget;
        _charged = charged;
        Estimate = estimate;
        Operation = operation;
        Deadline = deadline;
    }

    public int? IndexId { get; set; }

    public OperationIdentity Operation { get; }

    // The estimate of the request, which the coordinator reserves at the first try of the write.
    public long Estimate { get; }

    public ForwardedDeadline Deadline { get; }

    // Whether the write has begun to wait for memory, which armed its deadline (ArmDeadline).
    public bool Waited => _deadline is not null;

    public RecordedReplies Replies { get; }

    public ulong CorrelationId { get; }

    // The root after its envelope: its layout version, its root payload and its values out of line
    // (Replication.Load.BlockImport); empty for a delete and for a batch.
    public ReadOnlySequence<byte> Root { get; private set; }

    // Under the lock of the writes, once, when the write begins to wait for memory: the token its deadline
    // cancels. The timer is rounded up to the whole milliseconds the system timer counts, so that it never ends
    // a wait early.
    public CancellationToken ArmDeadline(TimeProvider time)
    {
        var left = Deadline.Left(time);

        _deadline = new CancellationTokenSource(left > TimeSpan.Zero ? TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)) : TimeSpan.Zero, time);
        return _deadline.Token;
    }

    // Outside the lock of the writes, before the write leaves the barrier of the close: records the
    // refusal of the write as its reply (docs/design/write-path.md, "Forwarded writes"). A LatticeException as it
    // is; the close of the master, which refused the write before it was executed, as Unavailable, not
    // executed; its deadline, the only token a forwarded write has, as Unavailable, not executed; and any other
    // exception, thrown before the dispatch for a defect of the child's validation, as Unavailable with its
    // message.
    public void Refuse(Exception exception)
    {
        var refusal = RefusalOf(exception);

        try
        {
            Replies.Refuse(CorrelationId, refusal, refusal.IndexName is null ? null : IndexId);
        }
        finally
        {
            ReleaseInput();
        }
    }

    // The write has ended: what the request charged is released, once, and its deadline runs no more.
    public void ReleaseInput()
    {
        Root = default;
        var charged = _charged;
        _charged = 0;
        _budget.Release(charged);
        _deadline?.Dispose();
    }

    // The reply that refuses a forwarded write for the exception that refused it (see Refuse).
    public static LatticeException RefusalOf(Exception exception) => exception switch
    {
        LatticeException refusal => refusal,
        ObjectDisposedException => new LatticeException(LatticeErrorEnum.Unavailable, "The master was closing and did not execute the write."),
        OperationCanceledException => DeadlinePassed(),
        _ => new LatticeException(LatticeErrorEnum.Unavailable, exception.Message),
    };

    // The refusal of a write the master waited for until half of the time its call had left.
    public static LatticeException DeadlinePassed() => new(LatticeErrorEnum.Unavailable,
        "The master could not start the write within half of the time its call had left, and did not execute it.");
}
