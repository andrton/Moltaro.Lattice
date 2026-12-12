using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// The decreasing maxima of suffixes of the pending history under the lock of the writes.
// A later entry at least as large outlives every smaller or equal predecessor. Each
// candidate enters once and leaves either at the back on append or at the front on release.
internal sealed class DeliveryMaxima
{
    private (long Length, ulong Sequence)[] _ring = [];
    private int _head;
    private int _count;

    public long Largest => _ring[_head].Length;

    public Array Backing => _ring;

    public long CapacityBytes => _ring.Length == 0 ? 0 : MemoryBudget.ArrayBytes<(long, ulong)>(_ring.Length);

    // A replacement needs no extra slot, even in a full ring.
    public void Reserve(long length)
    {
        if (_count == _ring.Length && (_count == 0 || _ring[Index(_count - 1)].Length > length))
        {
            var larger = new (long, ulong)[_count == 0 ? 4 : 2 * _count];
            for (var index = 0; index < _count; index++)
            {
                larger[index] = _ring[Index(index)];
            }

            _ring = larger;
            _head = 0;
        }
    }

    public void Append(long length, ulong sequence)
    {
        while (_count > 0 && _ring[Index(_count - 1)].Length <= length)
        {
            _count--;
        }

        _ring[Index(_count)] = (length, sequence);
        _count++;
    }

    public void Remove(ulong sequence)
    {
        if (_ring[_head].Sequence == sequence)
        {
            _head = Index(1);
            _count--;
        }
    }

    private int Index(int offset) => (_head + offset) % _ring.Length;
}
