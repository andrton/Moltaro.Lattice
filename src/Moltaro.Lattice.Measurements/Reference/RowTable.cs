using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The rows of one entity type of the reference: an array of row structs presized to the count of the
// fixture, which grows only when more roots are live than that, and a free list of the slots that deletes
// left, which an insert takes first. The free list is an array made at the first delete and released when
// its last slot is taken again, so that the rows hold nothing for it at rest.
internal sealed class RowTable<TRow>(int capacity)
    where TRow : struct
{
    private TRow[] _rows = new TRow[capacity];

    // The slots in use or freed, from the first: every slot below is a live row or on the free list.
    private int _used;

    private int[] _free = [];

    private int _freeCount;

    public int Live => _used - _freeCount;

    public ref TRow this[int slot] => ref _rows[slot];

    // A slot for a new row: the last freed, or the next one never used.
    public int Take()
    {
        if (_freeCount > 0)
        {
            var slot = _free[--_freeCount];

            if (_freeCount == 0)
            {
                _free = [];
            }

            return slot;
        }

        if (_used == _rows.Length)
        {
            Array.Resize(ref _rows, Math.Max(16, _rows.Length * 2));
        }

        return _used++;
    }

    // Clears the row of the slot, so that it holds no text or collection, and puts it on the free list.
    public void Free(int slot)
    {
        _rows[slot] = default;

        if (_freeCount == _free.Length)
        {
            Array.Resize(ref _free, Math.Max(16, _free.Length * 2));
        }

        _free[_freeCount++] = slot;
    }

    // The array of the rows, its slots without a live row as unused capacity, and the free list.
    public void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        var rowBytes = RuntimeLayout.ElementBytes(typeof(TRow));
        var unused = (_rows.Length - (long)Live) * rowBytes;

        ReferenceLayout.Add(attribution, FootprintComponentEnum.Data, RuntimeLayout.ArrayBytes(typeof(TRow), _rows.Length) - unused);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.UnusedCapacity, unused);
        ReferenceLayout.Add(attribution, FootprintComponentEnum.ControlAndGateMetadata,
            RuntimeLayout.ObjectBytes(GetType()) + (_free.Length == 0 ? 0 : RuntimeLayout.ArrayBytes(typeof(int), _free.Length)));
    }
}
