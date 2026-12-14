namespace Moltaro.Lattice.Engine.Writes;

// A write can be in one queue at a time under the write lock. Its two links allow
// withdrawal from anywhere without searching the queue. Admission order and delivery
// have separate links because they can span several of these queues.
internal struct WriteQueue
{
    private PendingWrite? _last;

    public PendingWrite? First { readonly get; private set; }

    public readonly bool IsEmpty => First is null;

    public void Append(PendingWrite write)
    {
        write.Previous = _last;
        if (_last is null)
        {
            First = write;
        }
        else
        {
            _last.Next = write;
        }

        _last = write;
    }

    public PendingWrite? TakeFirst()
    {
        var write = First;
        if (write is not null)
        {
            Remove(write);
        }

        return write;
    }

    public void Remove(PendingWrite write)
    {
        var previous = write.Previous;
        var next = write.Next;
        if (previous is null)
        {
            First = next;
        }
        else
        {
            previous.Next = next;
        }

        if (next is null)
        {
            _last = previous;
        }
        else
        {
            next.Previous = previous;
        }

        write.Previous = null;
        write.Next = null;
    }
}
