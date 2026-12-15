using System.Buffers;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// One forwarded request owns its input charge until publication, refusal or replay.
// It records the reply on its original connection, even after that connection ends
// (docs/design/write-path.md). A joined attempt can outlive the input.
internal sealed class ForwardedOrigin
{
    // What the request charged to the budget, 0 once it is released.
    private readonly MemoryBudget _budget;

    private long _charged;

    public ForwardedOrigin(RecordedReplies replies, ulong correlationId, ReadOnlySequence<byte> root,
        MemoryBudget budget, long charged, OperationIdentity operation)
    {
        Replies = replies;
        CorrelationId = correlationId;
        Root = root;
        _budget = budget;
        _charged = charged;
        Operation = operation;
    }

    public int? IndexId { get; set; }

    public OperationIdentity Operation { get; }

    public ForwardedAttempt? Attempt { get; set; }

    public RecordedReplies Replies { get; }

    public ulong CorrelationId { get; }

    // The root after its envelope: its layout version, its root payload and its values out of line
    // (Replication.Load.BlockImport); empty for a delete and for a batch.
    public ReadOnlySequence<byte> Root { get; private set; }

    // Outside the lock of the writes, before the write leaves the barrier of the close: records the
    // refusal of the write as its reply (docs/design/write-path.md, "Forwarded writes"). A LatticeException as it
    // is; the close of the master, which refused the write before it was executed, as Unavailable, not
    // executed; and any other exception, thrown before the dispatch for a defect of the child's
    // validation, as Unavailable with its message.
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

    // The write has ended: what the request charged is released, once.
    public void ReleaseInput()
    {
        Root = default;
        var charged = _charged;
        _charged = 0;
        _budget.Release(charged);
        Attempt?.ReleaseInput();
        Attempt = null;
    }

    // The reply that refuses a forwarded write for the exception that refused it (see Refuse).
    public static LatticeException RefusalOf(Exception exception) => exception switch
    {
        LatticeException refusal => refusal,
        ObjectDisposedException => new LatticeException(LatticeErrorEnum.Unavailable, "The master was closing and did not execute the write."),
        _ => new LatticeException(LatticeErrorEnum.Unavailable, exception.Message),
    };
}
