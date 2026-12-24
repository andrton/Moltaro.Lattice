using Moltaro.Lattice.Access;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Writes;

// A slot in the table of a MemoryOnly master, whose leadership is 0. Neither caller data nor exception objects
// survive an attempt. A sequence of zero means there has been no commit.
internal struct OperationReceipt
{
    public Guid Value;
    public long Generation;
    public long Expires;
    public LatticeFingerprint Fingerprint;
    public ulong Sequence;
    public bool Changed;
    public bool Active;
    public LatticeErrorEnum Error;
    public int? Member;
    public string? IndexName;
    public UpdateBitmap Updates;
    public TaskCompletionSource<OperationAnswer>? Joined;

    // One-based links in the hash bucket and in admission order.
    public int Next;
    public int Earlier;
    public int Later;

    public readonly OperationAnswer Answer(LatticeOperationId id)
    {
        var position = Sequence == 0 ? default : new LatticePosition(id.History, leadership: 0, Sequence);
        return new OperationAnswer(new LatticeWriteResult(position, Changed).WithOperation(id), Updates, Error, Member, IndexName);
    }
}
