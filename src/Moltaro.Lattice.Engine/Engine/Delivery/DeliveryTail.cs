using System.Buffers;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// One ordered history for all captures and streams. A cursor claims the suffix
// after its last Applied. The longest suffix has the largest sum less its largest
// transaction, and the oldest deadline. As long as that suffix exceeds either
// limit, remove every cursor tied there and trim to the next oldest position.
//
// Writes protects the chain, claims and history timer. It takes the cursor's
// gate only to detach it or advance past a released block. Senders take their
// own gate, and Writes only when it is free (EnsureCanSend), as waiting for Writes
// per frame can starve a healthy sender during sustained publication. Wake and
// ResetRevoked run outside both locks.
// With no cursors there are no blocks, metadata arrays or live timers.
// See docs/design/milestone-1-engine-contract.md, "The tail of the children".
internal sealed class DeliveryTail(long byteLimit, TimeSpan timeout, Lock writes, TimeProvider time) : IBufferWriter<byte>
{
    public const long DefaultCeiling = 32L * 1024 * 1024;

    public DeliveryTail() : this(DefaultCeiling, TimeSpan.FromSeconds(30), new Lock(), TimeProvider.System)
    {
    }

    public long ByteLimit { get; } = byteLimit;

    public TimeSpan PeerTimeout { get; } = timeout;

    public Lock Writes { get; } = writes;

    public TimeProvider Time { get; } = time;

    private DeliveryHistory? _history;
    private ITimer? _expiry;
    private ulong? _scheduled;

    // Senders read these before any socket submission. The first publication
    // sets the timestamp before making the pending flag visible. Advancing
    // the head publishes a later timestamp only after revoked cursors lost
    // their blocks. Reading an older stamp can only cause an extra recheck.
    private long _oldest;
    private volatile bool _pending;
    private DeliveryCursor? _resets;

    public long MetadataCapacityBytes => _history?.CapacityBytes ?? 0;

    public IEnumerable<Array> MetadataArrays() => _history?.Arrays() ?? [];

    // The bytes of a block: above the 85,000 bytes from which an array is in the large object heap, and
    // more than the largest span a transaction asks for at once, the payload of one block of the arena
    // with the envelopes before it. Chosen by measurement against 256 KiB (the scenarios following-children
    // and readers-beside-child): with blocks of 256 KiB a master with children allocated
    // 184 to 285 bytes a write for 16 callers against 171 to 205 with 1 MiB, and beside 16 readers its
    // collections of gen1 rose to 135 to 177 a window against 0 to 3, as the tail took blocks it had no
    // spare for more often.
    public const int BlockSize = 1024 * 1024;

    // The bytes of the array of one block, which the physical capacity of the tail counts (CapacityBytes).
    private static readonly long BlockArrayBytes = MemoryBudget.ArrayBytes<byte>(BlockSize);

    // The cursors of the children registered, few: one for each child connected or loading.
    private readonly List<DeliveryCursor> _cursors = [];

    // The blocks kept, from the oldest to the current one, which the next transaction is written into;
    // null while no cursor is registered.
    private DeliveryBlock? _first;

    private DeliveryBlock? _current;

    // A released block, emptied, that the next block taken refills.
    private DeliveryBlock? _spare;

    // The released prefix of the first block.
    private int _releasedAt;

    private long _capacityBytes;

    private int _captures;

    // The transaction between Begin and Commit: its sequence and length, the block its bytes are written
    // into and where, the end of its bytes in the current block once it continued in a block taken for it,
    // and the first such block.
    private ulong _sequence;

    private ulong _committed;

    private long _length;

    private DeliveryBlock? _writing;

    private int _writingAt;

    private int _currentEnd;

    private DeliveryBlock? _taken;

    // Completed at the next Wake; a waiting sender makes it, so that an append nobody waits for
    // allocates nothing.
    private TaskCompletionSource? _signal;

    // Whether a child or a capture is registered, so that a write that is published is appended.
    public bool Retains => _cursors.Count > 0;

    // The captures registered and not ended (EngineCounters.ActiveCaptures).
    public int ActiveCaptures => _captures;

    // The bytes of the transactions appended and not released (EngineCounters.PendingDeliveryBytes).
    public long PendingBytes => Volatile.Read(ref _history)?.PendingBytes ?? 0;

    // The physical capacity of the tail: the arrays of the blocks it holds, the spare included. It is
    // reported beside the budget and not charged to it (docs/design/storage-and-maintenance.md,
    // "The memory budget").
    public long CapacityBytes => Volatile.Read(ref _capacityBytes);

    // For the tests of the engine: the first block of the chain, the block taken for the transaction being
    // written, the spare block, and the number of the registered cursors.
    internal DeliveryBlock? FirstBlock => _first;

    internal DeliveryBlock? TakenBlock => _taken;

    internal DeliveryBlock? SpareBlock => _spare;

    internal int CursorCount => _cursors.Count;

    // Begins the transaction of the sequence, whose effects take the bytes given: its bytes are written
    // through GetSpan and Advance, its header first, and appended by Commit.
    public void Begin(ulong sequence, long effectsLength)
    {
        var current = _current!;

        _sequence = sequence;
        _length = TransactionFormat.HeaderSize + effectsLength;
        _history!.Reserve(_length);
        _expiry ??= PeerDeadline.CreateTimer(Time, static state => ((DeliveryTail)state!).Expire(), this);

        _writing = current;
        _writingAt = current.Used;
        _taken = null;

        if (_length <= BlockSize && _length > BlockSize - _writingAt && _writingAt > 0)
        {
            Continue();
        }
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (_writing!.Bytes.Length - _writingAt < Math.Max(sizeHint, 1))
        {
            Continue();
        }

        return _writing!.Bytes.AsMemory(_writingAt);
    }

    public void Advance(int count) => _writingAt += count;

    // Publish the first deadline before the position becomes visible. A sender
    // can otherwise miss it during index removal or retirement after publication.
    public long PublicationTimestamp()
    {
        var now = Time.GetTimestamp();
        if (!_pending)
        {
            Volatile.Write(ref _oldest, now);
            _pending = true;
        }

        return now;
    }

    // Standalone encoders publish at Commit. The master has already made its
    // position visible and gives us the timestamp of that earlier publication.
    public void Commit() => Commit(PublicationTimestamp());

    public void Commit(long publishedAt)
    {
        _writing!.Used = _writingAt;
        if (_taken is not null)
        {
            _current!.Used = _currentEnd;
            _current.Next = _taken;
            _current = _writing;
            _taken = null;
            ReleaseConsumedBlocks();
        }

        _writing = null;
        _history!.Append(_sequence, _length, publishedAt);
        Enforce(Time.GetTimestamp());

        // Only now can any surviving sender see the next transaction. Its
        // reply, all of its blocks and its history claim are already complete.
        Volatile.Write(ref _committed, _sequence);
    }

    // Until Commit the current block's published end has not moved and the
    // additional blocks are a separate chain. Drop only that chain on a fault,
    // preserving earlier commits and the claims on them.
    public void DiscardUncommitted()
    {
        if (PendingBytes == 0)
        {
            _pending = false;
        }

        _writing = null;
        while (_taken is not null)
        {
            _taken = _taken.Next;
            Volatile.Write(ref _capacityBytes, _capacityBytes - BlockArrayBytes);
        }
    }

    public DeliveryCursor Subscribe(ulong startPosition, Action? reset = null)
    {
        if (_current is null)
        {
            _current = Take();
            _first = _current;
            _releasedAt = 0;
            _history = new DeliveryHistory();
        }

        var cursor = new DeliveryCursor(_current, _current.Used, startPosition, reset);
        _cursors.Add(cursor);
        _captures++;
        return cursor;
    }

    public void EndCapture(DeliveryCursor cursor)
    {
        if (cursor.Capturing)
        {
            cursor.Capturing = false;
            _captures--;
        }
    }

    public bool Acknowledge(DeliveryCursor cursor, ulong applied)
    {
        // A timer callback may have been queued but not run. An Applied arriving
        // at the deadline cannot reclaim a position whose claim already expired.
        var now = Time.GetTimestamp();
        Enforce(now);
        if (cursor.Block is null || applied < cursor.Acknowledged || applied > cursor.Sent)
        {
            return false;
        }

        if (cursor.Acknowledged != applied)
        {
            cursor.Acknowledged = applied;
            Release();
            Schedule();
        }

        return true;
    }

    // Even bytes already copied into a frame need a live claim at the next socket call. Only a
    // possibly expired head requires checking all claims, and only while no write holds Writes:
    // that write revokes them at its publication, or the timer after it, so no send waits for a
    // write. The same hold takes what it revoked.
    public void EnsureCanSend(DeliveryCursor cursor)
    {
        while (_pending && Time.GetElapsedTime(Volatile.Read(ref _oldest)) >= PeerTimeout && Writes.TryEnter())
        {
            DeliveryCursor? resets;
            try
            {
                Enforce(Time.GetTimestamp());
                resets = TakeResets();
            }
            finally
            {
                Writes.Exit();
            }

            Reset(resets);
        }

        if (cursor.Block is null)
        {
            throw new IOException("The child lost its claim on delivery.");
        }
    }

    public void Unsubscribe(DeliveryCursor cursor)
    {
        if (_cursors.Remove(cursor))
        {
            Detach(cursor);
            Release();
            Schedule();
        }
    }

    private void Detach(DeliveryCursor cursor)
    {
        EndCapture(cursor);
        lock (cursor.Gate)
        {
            cursor.Block = null;
        }
    }

    // Any thread outside the lock. A refusal can race a publication, so only one
    // of them takes the detached list. No socket or cancellation runs under Writes.
    public void ResetRevoked()
    {
        if (Volatile.Read(ref _resets) is null)
        {
            return;
        }

        DeliveryCursor? resets;
        lock (Writes)
        {
            resets = TakeResets();
        }

        Reset(resets);
    }

    // Under Writes.
    private DeliveryCursor? TakeResets()
    {
        var resets = _resets;
        _resets = null;

        return resets;
    }

    private static void Reset(DeliveryCursor? resets)
    {
        while (resets is { } cursor)
        {
            resets = cursor.NextReset;
            cursor.NextReset = null;
            cursor.Reset!();
        }
    }

    public void Wake()
    {
        Interlocked.Exchange(ref _signal, null)?.TrySetResult();
        ResetRevoked();
    }

    // Under the cursor gate. A sender at the end of one complete transaction
    // must not read the next until it has seen the publication in Commit.
    public bool HasTransaction(DeliveryCursor cursor)
    {
        if (cursor.Block is null)
        {
            throw new IOException("The delivery cursor was removed.");
        }

        return cursor.Sent < Volatile.Read(ref _committed);
    }

    // Register the signal before looking for work. A concurrent publication
    // or reply either completes it or is already visible. The asynchronous
    // wait holds no block.
    public Task WhenMore(DeliveryCursor cursor, RecordedReplies replies)
    {
        var signal = Volatile.Read(ref _signal);
        if (signal is null)
        {
            var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            signal = Interlocked.CompareExchange(ref _signal, made, null) ?? made;
        }

        lock (cursor.Gate)
        {
            if (HasTransaction(cursor) || replies.HasReplies)
            {
                return Task.CompletedTask;
            }
        }

        return signal.Task;
    }

    private void Enforce(long now)
    {
        while (_history is { PendingBytes: > 0 } pending &&
            (pending.BeyondLargest > ByteLimit || Time.GetElapsedTime(pending.Oldest, now) >= PeerTimeout))
        {
            for (var index = _cursors.Count - 1; index >= 0; index--)
            {
                var cursor = _cursors[index];
                if (cursor.Acknowledged < pending.FirstSequence)
                {
                    _cursors.RemoveAt(index);
                    Detach(cursor);
                    if (cursor.Reset is not null)
                    {
                        cursor.NextReset = _resets;
                        _resets = cursor;
                    }
                }
            }

            Release();
        }

        Schedule();
    }

    // Only the oldest publication determines when to wake.
    private void Schedule()
    {
        if (_history is not { PendingBytes: > 0 } pending)
        {
            _pending = false;
            if (_scheduled is not null)
            {
                _expiry!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _scheduled = null;
            }

            return;
        }

        if (_scheduled == pending.FirstSequence)
        {
            return;
        }

        _scheduled = pending.FirstSequence;
        Volatile.Write(ref _oldest, pending.Oldest);
        // Releasing a large prefix must not extend the next claim's lifetime.
        var remaining = PeerTimeout - Time.GetElapsedTime(pending.Oldest);
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        _expiry!.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        lock (Writes)
        {
            // A stale or early notification must recheck the current oldest entry.
            _scheduled = null;
            Enforce(Time.GetTimestamp());
        }

        ResetRevoked();
    }

    // The transaction continues in a block taken for it (docs/design/milestone-1-engine-contract.md, "The tail
    // of the children").
    private void Continue()
    {
        var next = Take();

        if (ReferenceEquals(_writing, _current))
        {
            _currentEnd = _writingAt;
            _taken = next;
        }
        else
        {
            _writing!.Used = _writingAt;
            _writing.Next = next;
        }

        _writing = next;
        _writingAt = 0;
    }

    // A block to write into: the spare, emptied when it was let go of, or a new one.
    private DeliveryBlock Take()
    {
        if (_spare is not { } block)
        {
            block = new DeliveryBlock(BlockSize);
            Volatile.Write(ref _capacityBytes, _capacityBytes + BlockArrayBytes);
        }

        _spare = null;

        return block;
    }

    // Acknowledgements release an entire prefix. The FIFO supplies its exact
    // lengths, so removing transactions never decodes their headers again.
    private void Release()
    {
        if (_cursors.Count == 0)
        {
            _expiry?.Dispose();
            _expiry = null;
            _scheduled = null;
            _history = null;
            _first = null;
            _current = null;
            _spare = null;
            _taken = null;
            _writing = null;
            Volatile.Write(ref _capacityBytes, 0);
            return;
        }

        var lowest = ulong.MaxValue;
        foreach (var cursor in _cursors)
        {
            lowest = Math.Min(lowest, cursor.Acknowledged);
        }

        var pending = _history!;
        while (pending.PendingBytes > 0 && pending.FirstSequence <= lowest)
        {
            var left = pending.RemoveFirst();
            while (left > 0)
            {
                var count = (int)Math.Min(left, _first!.Used - _releasedAt);
                _releasedAt += count;
                left -= count;
                ReleaseConsumedBlocks();
            }
        }
    }

    // Every remaining cursor has already sent the whole released prefix. A
    // cursor standing at the very end must advance when the next block appears,
    // even if its sender is currently suspended with a full frame buffer.
    private void ReleaseConsumedBlocks()
    {
        while (_releasedAt == _first!.Used && _first.Next is { } next)
        {
            var passed = _first;
            foreach (var cursor in _cursors)
            {
                lock (cursor.Gate)
                {
                    if (ReferenceEquals(cursor.Block, passed))
                    {
                        cursor.Block = next;
                        cursor.Offset = 0;
                    }
                }
            }

            _first = next;
            _releasedAt = 0;
            passed.Reset();
            if (_spare is null)
            {
                _spare = passed;
            }
            else
            {
                Volatile.Write(ref _capacityBytes, _capacityBytes - BlockArrayBytes);
            }
        }
    }
}
