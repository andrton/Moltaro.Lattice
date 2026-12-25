using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// The pending suffix of the shared history. Publication order makes the sequence
// implicit in the FIFO. The first entry belongs to the next sequence needed by
// the slowest child. All access is under the lock of the writes. Dropping this
// object on the last removal releases both the FIFO and the maxima.
internal sealed class DeliveryHistory
{
    private readonly DeliveryMaxima _maxima = new();
    private DeliveryPage? _first;
    private DeliveryPage? _last;
    private int _pages;
    private int _start;
    private int _end;

    // Only the publishing thread or a connection under Writes changes the count.
    // Local inspection can read it without walking the history or taking that lock.
    private long _pendingBytes;

    public long PendingBytes => Volatile.Read(ref _pendingBytes);

    public ulong FirstSequence { get; private set; }

    public ulong LastSequence { get; private set; }

    public long Oldest => _first!.Entries[_start].Timestamp;

    public long BeyondLargest => PendingBytes - _maxima.Largest;

    // When the pending transaction of the sequence was published. Most children lack little, so one in the last page is
    // found without a walk, as one in the first is.
    public long PublishedAt(ulong sequence)
    {
        var fromEnd = LastSequence - sequence;
        if (fromEnd < (ulong)_end)
        {
            return _last!.Entries[_end - 1 - (int)fromEnd].Timestamp;
        }

        var page = _first!;
        var place = (int)(sequence - FirstSequence) + _start;
        for (; place >= DeliveryPage.Size; place -= DeliveryPage.Size)
        {
            page = page.Next!;
        }

        return page.Entries[place].Timestamp;
    }

    // The bytes of the pending transactions through the sequence: a walk over all of them, once for each return of a child.
    public long LengthThrough(ulong sequence)
    {
        var length = 0L;
        var page = _first;
        var place = _start;
        for (var next = FirstSequence; next <= sequence; next++)
        {
            if (place == DeliveryPage.Size)
            {
                page = page!.Next;
                place = 0;
            }

            length += page!.Entries[place++].Length;
        }

        return length;
    }

    public long CapacityBytes =>
        _pages * MemoryBudget.ArrayBytes<(long, long)>(DeliveryPage.Size) + _maxima.CapacityBytes;

    public IEnumerable<Array> Arrays()
    {
        for (var page = _first; page is not null; page = page.Next)
        {
            yield return page.Entries;
        }

        if (_maxima.Backing.Length != 0)
        {
            yield return _maxima.Backing;
        }
    }

    // Before publication, make room without changing the pending suffix.
    public void Reserve(long length)
    {
        _maxima.Reserve(length);
        if (_last is null)
        {
            _first = _last = new DeliveryPage();
            _pages = 1;
        }
        else if (PendingBytes > 0 && _end == DeliveryPage.Size)
        {
            _last.Next = new DeliveryPage();
            _last = _last.Next;
            _pages++;
            _end = 0;
        }
    }

    public void Append(ulong sequence, long length, long timestamp)
    {
        if (PendingBytes == 0)
        {
            FirstSequence = sequence;
            _start = 0;
            _end = 0;
        }

        LastSequence = sequence;
        _last!.Entries[_end++] = (length, timestamp);
        Volatile.Write(ref _pendingBytes, _pendingBytes + length);
        _maxima.Append(length, sequence);
    }

    public long RemoveFirst()
    {
        var length = _first!.Entries[_start++].Length;
        _maxima.Remove(FirstSequence++);
        Volatile.Write(ref _pendingBytes, _pendingBytes - length);
        if (_start == DeliveryPage.Size && _first.Next is not null)
        {
            _first = _first.Next;
            _start = 0;
            _pages--;
        }

        return length;
    }
}
