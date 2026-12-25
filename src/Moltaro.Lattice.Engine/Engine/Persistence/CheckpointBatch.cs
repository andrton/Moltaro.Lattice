using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Persistence;

// The roots of one save of a checkpoint, copied out of the arena: the saved form of the key of each and
// its row (SavedRow), in the pieces of one buffer, and what the checkpoint has saved so far. Everything it
// holds is charged to the budget until it is disposed; the buffer and the arrays serve every save of the
// checkpoint. Only the task of the checkpoint uses it.
internal sealed class CheckpointBatch : IDisposable
{
    // The most roots of one save, and about the most bytes of their keys and rows: one save is one transaction
    // of the provider, which a commit of the journal may wait beside. A reopen reads the base in runs of the
    // same bounds (BaseRun).
    public const int MostRoots = 1024;

    public const int MostBytes = 4 << 20;

    private readonly TransferBuffer _buffer;

    private readonly LatticeSavedRoot[] _roots;

    // Where the row of each root starts in the buffer, and where it ends.
    private readonly long[] _starts;

    private readonly long[] _ends;

    // The saved keys longer than a piece of the buffer, each in an array of its own, and their bytes.
    private readonly List<byte[]> _longKeys = [];

    private long _longKeyBytes;

    private readonly IncrementalHash _digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    private long _rowStart;

    public CheckpointBatch(MemoryBudget budget, int roots)
    {
        Budget = budget;
        _buffer = new TransferBuffer(budget);
        _roots = [];
        _starts = [];
        _ends = [];
        try
        {
            _roots = budget.Allocate<LatticeSavedRoot>(roots);
            _starts = budget.Allocate<long>(roots);
            _ends = budget.Allocate<long>(roots);
        }
        catch
        {
            // A refused array gives back the arrays made before it.
            Dispose();
            throw;
        }
    }

    public MemoryBudget Budget { get; }

    // The roots copied and not saved yet.
    public int Count { get; private set; }

    public bool IsFull => Count == _roots.Length || _buffer.Length + _longKeyBytes >= MostBytes;

    // The saves made so far, and the roots they saved.
    public int Saves { get; private set; }

    public long Roots { get; private set; }

    // Inside the protection of reads, with the root live: copies its key and its row, but the digest.
    public void Add(EntityTable table, long rootId, ulong lastMutation, uint memberMark, ArenaAddress root, Arena arena)
    {
        var reader = new Storage.Roots.RootReader(arena, table.Layout, root);
        var length = table.Keys.SavedKeyLength(reader);
        Memory<byte> key;
        if (length <= TransferBuffer.PieceSize)
        {
            key = _buffer.GetMemory(length)[..length];
            table.Keys.WriteSavedKey(reader, key.Span);
            _buffer.Advance(length);
        }
        else
        {
            var bytes = Budget.Allocate<byte>(length);
            _longKeys.Add(bytes);
            _longKeyBytes += length;
            table.Keys.WriteSavedKey(reader, bytes);
            key = bytes;
        }

        _rowStart = _buffer.Length;
        SavedRow.WriteHeader(_buffer.GetSpan(SavedRow.HeaderSize), (uint)table.EntityType.Id, rootId, lastMutation, memberMark);
        _buffer.Advance(SavedRow.HeaderSize);
        BlockExport.Write(_buffer, arena, table.Layout, root);
        _roots[Count] = new LatticeSavedRoot(table.EntityType.Id, key, rootId, default);
    }

    // After the protection: ends the row Add began with its digest.
    public void Seal()
    {
        foreach (var piece in _buffer.Sequence.Slice(_rowStart))
        {
            _digest.AppendData(piece.Span);
        }

        _digest.GetHashAndReset(_buffer.GetSpan(SavedRow.DigestSize));
        _buffer.Advance(SavedRow.DigestSize);
        _starts[Count] = _rowStart;
        _ends[Count] = _buffer.Length;
        Count++;
    }

    // Leaves out every root copied before its delete, whose ID a save of the checkpoint removes: the row is not
    // stored again, and the store need not apply the removals of a save after its roots. Its bytes stay in the
    // buffer until Saved.
    public void LeaveOut(List<ReadOnlyMemory<long>> removals)
    {
        if (Count == 0 || removals.Count == 0)
        {
            return;
        }

        var live = new HashSet<long>(Count);
        for (var index = 0; index < Count; index++)
        {
            live.Add(_roots[index].RootId);
        }

        var anyDeleted = false;
        foreach (var piece in removals)
        {
            foreach (var rootId in piece.Span)
            {
                anyDeleted |= live.Remove(rootId);
            }
        }

        if (!anyDeleted)
        {
            return;
        }

        var kept = 0;
        for (var index = 0; index < Count; index++)
        {
            if (live.Contains(_roots[index].RootId))
            {
                _roots[kept] = _roots[index];
                _starts[kept] = _starts[index];
                _ends[kept] = _ends[index];
                kept++;
            }
        }

        Array.Clear(_roots, kept, Count - kept);
        Count = kept;
    }

    // The roots to save, valid until Saved.
    public ReadOnlyMemory<LatticeSavedRoot> Take()
    {
        var rows = _buffer.Sequence;
        for (var index = 0; index < Count; index++)
        {
            _roots[index] = _roots[index] with { Image = rows.Slice(_starts[index], _ends[index] - _starts[index]) };
        }

        return _roots.AsMemory(0, Count);
    }

    // Once the provider saved what Take gave: the batch is empty again.
    public void Saved()
    {
        Saves++;
        Roots += Count;
        Array.Clear(_roots, 0, Count);
        Count = 0;
        _buffer.Clear();
        ReleaseLongKeys();
    }

    // Once the provider saved removals without the roots of the batch, which it keeps.
    public void SavedRemovals() => Saves++;

    public void Dispose()
    {
        _buffer.Dispose();
        Budget.Release(_roots);
        Budget.Release(_starts);
        Budget.Release(_ends);
        ReleaseLongKeys();
        _digest.Dispose();
    }

    private void ReleaseLongKeys()
    {
        foreach (var key in _longKeys)
        {
            Budget.Release(key);
        }

        _longKeys.Clear();
        _longKeyBytes = 0;
    }
}
