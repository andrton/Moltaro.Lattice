using System.Buffers;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// The first segment owns the writer and the charge until the provider returns.
// A direct delete has a fixed envelope covered by the write estimate, even when
// the key occupies many blocks. Longer entries reserve each array before use.
// Only the publishing thread writes, then the provider borrows the sequence.
internal sealed class JournalBuffer : ReadOnlySequenceSegment<byte>, IBufferWriter<byte>
{
    private readonly MemoryBudget _budget;
    private readonly byte[] _bytes;
    private JournalBuffer _tail;
    private long _reserved;

    public JournalBuffer(MemoryBudget budget, int capacity, bool fixedEnvelope)
    {
        _budget = budget;
        _tail = this;
        _bytes = fixedEnvelope ? new byte[capacity] : budget.Allocate<byte>(capacity);
        _reserved = fixedEnvelope ? 0 : MemoryBudget.ArrayBytes<byte>(capacity);
    }

    public ReadOnlySequence<byte> Sequence => new(this, 0, _tail, _tail.Memory.Length);

    public void Advance(int count) => _tail.Memory = _tail._bytes.AsMemory(0, _tail.Memory.Length + count);

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (_tail._bytes.Length - _tail.Memory.Length < Math.Max(1, sizeHint))
        {
            var capacity = Math.Max(sizeHint, Math.Min(_tail._bytes.Length * 2, TransferBuffer.PieceSize));
            var next = new JournalBuffer(_budget, capacity, fixedEnvelope: false)
            {
                RunningIndex = checked(_tail.RunningIndex + _tail.Memory.Length),
            };
            _reserved += next._reserved;
            _tail.Next = next;
            _tail = next;
        }

        return _tail._bytes.AsMemory(_tail.Memory.Length);
    }

    public void Release()
    {
        if (_reserved != 0)
        {
            _budget.Release(_reserved);
        }
    }
}
