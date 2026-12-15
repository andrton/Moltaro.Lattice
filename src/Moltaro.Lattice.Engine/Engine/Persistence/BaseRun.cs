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
    // The most roots of one run, as of one save of a checkpoint (CheckpointBatch).
    public const int MostRoots = 1024;

    // The most bytes of the images of one run, as of one save of a checkpoint; a longer image is a run of its
    // own. The room grows to it as the base needs, so that a small base takes a small run.
    private const int MostBytes = 4 << 20;

    private readonly MemoryBudget _budget;

    private readonly Row[] _rows;

    private byte[] _images = [];

    private int _used;

    // BudgetRefusedException when the budget cannot hold the run.
    public BaseRun(MemoryBudget budget)
    {
        _budget = budget;
        _rows = budget.Allocate<Row>(MostRoots);
    }

    public int Count { get; private set; }

    // Whether the run has room for the row given; an empty run takes any row.
    public bool Fits(in ReadOnlySequence<byte> row) => Count == 0 || (Count < MostRoots && _used + row.Length <= MostBytes);

    public ref readonly Row this[int index] => ref _rows[index];

    // The image of the row at the index given, valid until Clear.
    public ReadOnlySequence<byte> Image(int index) => new(_images, _rows[index].Start, _rows[index].Length);

    // For a row that fits: checks its digest and keeps its header and a copy of its image; damage otherwise.
    public void Add(in ReadOnlySequence<byte> row)
    {
        var image = SavedRow.Read(row, out var typeId, out var rootId, out var lastMutation, out var member);
        var length = checked((int)image.Length);
        var end = checked(_used + length);
        if (end > _images.Length)
        {
            _budget.Grow(ref _images, Math.Max(end, Math.Min(MostBytes, 2 * _images.Length)));
        }

        image.CopyTo(_images.AsSpan(_used));
        _rows[Count++] = new Row(typeId, rootId, lastMutation, member, _used, length, row.Length);
        _used = end;
    }

    // Once the run is placed: empty again, keeping its room.
    public void Clear()
    {
        Count = 0;
        _used = 0;
    }

    public void Dispose()
    {
        _budget.Release(_rows);
        _budget.Release(_images);
        _images = [];
    }

    // The header of a saved row, where its image lies in the run, and the length of the whole row.
    public readonly record struct Row(uint TypeId, long RootId, ulong LastMutation, uint Member, int Start, int Length, long RowLength);
}
