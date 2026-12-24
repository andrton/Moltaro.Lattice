using System.Buffers;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Persistence;

// A run of saved roots read from the base and not placed yet (DurableRecovery): each row's digest checked
// and its header read as it arrives, outside the lock of the writes, and its image copied out of the
// provider's buffer, which the next row reuses. Recovery places a full run under one hold of the lock and
// publishes it once. Its arrays are charged to the budget until it is disposed; one side of BaseRuns at a
// time uses it.
internal sealed class BaseRun : IDisposable
{
    private readonly MemoryBudget _budget;

    private readonly Row[] _rows;

    private byte[] _images = [];

    // The end of the images in _images, and the bytes of the whole rows they came from.
    private int _used;

    private long _rowBytes;

    // BudgetRefusedException when the budget cannot hold the run.
    public BaseRun(MemoryBudget budget)
    {
        _budget = budget;
        _rows = budget.Allocate<Row>(CheckpointBatch.MostRoots);
    }

    public int Count { get; private set; }

    // Whether the run has room for the row given within the bounds of one save of a checkpoint
    // (CheckpointBatch), counted in whole rows without the keys beside them; an empty run takes any row. The room
    // of the images grows as the base needs, so that a small base takes a small run.
    public bool Fits(in ReadOnlySequence<byte> row) =>
        Count == 0 || (Count < CheckpointBatch.MostRoots && _rowBytes + row.Length <= CheckpointBatch.MostBytes);

    public ref readonly Row this[int index] => ref _rows[index];

    // The image of the row at the index given, valid until Clear.
    public ReadOnlySequence<byte> Image(int index) => new(_images, _rows[index].Start, _rows[index].Length);

    // For a row that fits: checks its digest and keeps its header and a copy of its image; damage otherwise.
    public void Add(in ReadOnlySequence<byte> row)
    {
        var image = SavedRow.Read(row, out var typeId, out var rootId, out var lastMutation, out var memberMark);
        var length = checked((int)image.Length);
        var end = checked(_used + length);
        if (end > _images.Length)
        {
            _budget.Grow(ref _images, Math.Max(end, Math.Min(CheckpointBatch.MostBytes, 2 * _images.Length)));
        }

        image.CopyTo(_images.AsSpan(_used));
        _rows[Count++] = new Row(typeId, rootId, lastMutation, memberMark, _used, length, row.Length);
        _used = end;
        _rowBytes += row.Length;
    }

    // Once the run is placed: empty again, keeping its room.
    public void Clear()
    {
        Count = 0;
        _used = 0;
        _rowBytes = 0;
    }

    public void Dispose()
    {
        _budget.Release(_rows);
        _budget.Release(_images);
        _images = [];
    }

    // The header of a saved row, where its image lies in the run, and the length of the whole row.
    public readonly record struct Row(uint TypeId, long RootId, ulong LastMutation, uint MemberMark, int Start, int Length, long RowLength);
}
