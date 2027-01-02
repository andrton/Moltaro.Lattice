using System.Buffers;
using System.Diagnostics;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// The committed transactions a child still lacks, in one ordered history for all of them: those that load, those that
// follow and those that lost their connection (docs/design/milestone-1-engine-contract.md, "The tail of the children").
// Writes protects the chain, the cursors and the timer; the gate of a cursor, taken inside Writes and never around it, its
// place in the chain. A sender takes its own gate, and Writes only when it is free (EnsureCanSend). Wake and ResetRevoked
// run outside both.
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

    // For the tests of the engine: EngineTestInputs.BeforeSendersWake.
    public Action? BeforeSignal { get; init; }

    private DeliveryHistory? _history;
    private ITimer? _expiry;
    private ulong? _scheduled;

    // Senders read these before any socket submission: from when the age counts that
    // ends a child first, and whether there is one. The first publication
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

    // The cursors of the children registered, few: one for each child connected or loading, and the claims.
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

    // Whether a child, a capture or a claim is registered, so that a write that is published is appended.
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
    // written, the spare block, and the numbers of the registered cursors and of the claims among them.
    internal DeliveryBlock? FirstBlock => _first;

    internal DeliveryBlock? TakenBlock => _taken;

    internal DeliveryBlock? SpareBlock => _spare;

    internal int CursorCount => _cursors.Count;

    internal int ClaimCount => _cursors.Count(static cursor => cursor.LostAt is not null);

    // Begins the transaction of the sequence, whose effects take the bytes given: its bytes are written
    // through GetSpan and Advance, its header first, and appended by Commit.
    public void Begin(ulong sequence, long effectsLength)
    {
        var current = _current!;

        _sequence = sequence;
        _length = TransactionFormat.HeaderSize + effectsLength;
        _history!.Reserve(_length);
        PrepareExpiry();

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
        // The deadline published for the change that is dropped goes with it.
        Schedule();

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

    // Under Writes: the connection of the child ended and the instance may come back. In this one hold its cursor becomes
    // the claim of that instance, its only one: the changes it has not confirmed stay, within the limits that hold for a
    // connected child. A child that was still loading comes back as nothing, and one whose cursor was revoked has no claim.
    public void Leave(DeliveryCursor cursor, Guid instance)
    {
        Debug.Assert(Writes.IsHeldByCurrentThread, "A cursor becomes a claim outside the lock of the writes.");

        if (cursor.Capturing)
        {
            Unsubscribe(cursor);
            return;
        }

        if (cursor.Block is null)
        {
            return;
        }

        var now = Time.GetTimestamp();
        EndPause(cursor, now);
        EndLoading(cursor, now);
        Detach(cursor);
        RemoveClaim(ClaimOf(instance));
        cursor.Reset = null;
        cursor.Instance = instance;
        cursor.LostAt = now;
        PrepareExpiry();
        Reschedule();
    }

    // Under Writes: the instance, which has applied the sequence, not above the one published, goes on with the change after
    // it and takes its claim back; null when the tail no longer holds that change, for this child or for another one.
    public DeliveryCursor? Resume(Guid instance, ulong applied, ulong published, Action reset)
    {
        Debug.Assert(Writes.IsHeldByCurrentThread, "A child resumes outside the lock of the writes.");

        var now = Time.GetTimestamp();
        Enforce(now);
        var pending = _history is { PendingBytes: > 0 } history ? history : null;
        if (applied != published && (pending is null || applied + 1 < pending.FirstSequence))
        {
            return null;
        }

        var claim = ClaimOf(instance);
        var resumed = Subscribe(applied, reset);
        EndCapture(resumed);
        if (applied != published)
        {
            (resumed.Block, resumed.Offset) = PlaceAfter(applied);
        }

        // Without a claim from now on: the change can be held only for a child the master does not read, and be of age.
        resumed.CountsFrom = claim?.CountsFrom ?? now;
        RemoveClaim(claim);
        Reschedule();
        return resumed;
    }

    private DeliveryCursor? ClaimOf(Guid instance) =>
        _cursors.Find(cursor => cursor.LostAt is not null && cursor.Instance == instance);

    private void RemoveClaim(DeliveryCursor? claim)
    {
        if (claim is not null)
        {
            _cursors.Remove(claim);
            Release();
        }
    }

    // Under Writes: where the pending transaction after the sequence begins.
    private (DeliveryBlock Block, int Offset) PlaceAfter(ulong sequence)
    {
        var block = _first!;
        var offset = _releasedAt;
        var left = _history!.LengthThrough(sequence);
        while (left > block.Used - offset)
        {
            left -= block.Used - offset;
            block = block.Next!;
            offset = 0;
        }

        return (block, offset + (int)left);
    }

    // Under Writes, once the master has ended and no connection is left: no child finds its claim here again.
    public void DropClaims()
    {
        if (_cursors.RemoveAll(static cursor => cursor.LostAt is not null) > 0)
        {
            Release();
            Reschedule();
        }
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

        // The first Applied after a load may name the position at which it began.
        if (EndLoading(cursor, now) || cursor.Acknowledged != applied)
        {
            cursor.Acknowledged = applied;
            Release();
            Schedule();
        }

        return true;
    }

    // Under Writes: from now on the age of a change counts against a child that loaded; false for any other.
    private static bool EndLoading(DeliveryCursor cursor, long now)
    {
        if (!cursor.Loading)
        {
            return false;
        }

        cursor.Loading = false;
        cursor.CountsFrom = now;
        return true;
    }

    // For the receiver of the child, around a wait in which the master does not read what the child sends: that time is
    // left out of the age of the oldest change the child has not confirmed. The byte limit holds meanwhile.
    public void StopReading(DeliveryCursor cursor)
    {
        lock (Writes)
        {
            // The claim of a connection that ended meanwhile keeps its age.
            if (cursor.Block is not null)
            {
                cursor.UnreadSince = Time.GetTimestamp();
            }
        }
    }

    public void ReadOn(DeliveryCursor cursor)
    {
        lock (Writes)
        {
            // A connection that ended meanwhile ended the pause (Leave), or its cursor is gone.
            if (cursor.Block is not null && EndPause(cursor, Time.GetTimestamp()))
            {
                Reschedule();
            }
        }
    }

    // Under Writes: the time of a pause is left out of the age of the change the child lacks; true when it lacks one.
    private bool EndPause(DeliveryCursor cursor, long now)
    {
        if (cursor.UnreadSince is not { } since)
        {
            return false;
        }

        cursor.UnreadSince = null;
        if (AgeCountsFrom(cursor) is not { } start)
        {
            return false;
        }

        cursor.CountsFrom = start < since ? start + (now - since) : now;
        return true;
    }

    // Under Writes: from when the age counts that ends the cursor: that of the oldest change its child has not confirmed,
    // or, once a child without a connection has confirmed all, that of its loss. Null for any other child that has confirmed
    // all, for one that loads, and while the master does not read it.
    private long? AgeCountsFrom(DeliveryCursor cursor)
    {
        if (cursor.Loading || cursor.UnreadSince is not null)
        {
            return null;
        }

        return _history is { PendingBytes: > 0 } pending && cursor.Acknowledged < pending.LastSequence
            ? Math.Max(cursor.CountsFrom, pending.PublishedAt(cursor.Acknowledged + 1))
            : cursor.LostAt;
    }

    private bool IsOfAge(DeliveryCursor cursor, long now) =>
        AgeCountsFrom(cursor) is { } start && Time.GetElapsedTime(start, now) >= PeerTimeout;

    // Even bytes already copied into a frame need a live claim at the next socket call. Only a
    // possibly expired head requires checking all claims, and only while nothing holds Writes, so
    // that no send waits for a write or for a turn of the maintenance. A write revokes them at its
    // publication; after any other holder the timer or the next send does. The same hold takes
    // what it revoked.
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
        try
        {
            BeforeSignal?.Invoke();
            Interlocked.Exchange(ref _signal, null)?.TrySetResult();
        }
        catch (Exception)
        {
            // Only a hint is lost: each sender looks again when its next sign of life is due, and finds what it was to be
            // woken for. Nothing that is recorded or published before it has failed, and outcomes wait behind it.
        }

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
        while (_history is { } pending)
        {
            // No age is older than _oldest, which Schedule moves on below.
            var beyondLimit = pending.PendingBytes > 0 && pending.BeyondLargest > ByteLimit;
            if (!beyondLimit && !(_pending && Time.GetElapsedTime(_oldest, now) >= PeerTimeout))
            {
                break;
            }

            // The oldest change may stay for a child the master did not read: the next deadline is then another one.
            _scheduled = null;
            var revoked = false;
            for (var index = _cursors.Count - 1; index >= 0; index--)
            {
                var cursor = _cursors[index];
                if (beyondLimit ? cursor.Acknowledged < pending.FirstSequence : IsOfAge(cursor, now))
                {
                    revoked = true;
                    _cursors.RemoveAt(index);
                    Detach(cursor);
                    if (cursor.Reset is not null)
                    {
                        cursor.NextReset = _resets;
                        _resets = cursor;
                    }
                }
            }

            if (!revoked)
            {
                break;
            }

            Release();
        }

        Schedule();
    }

    // The timer ends the claims on a master that no longer writes, too.
    private void PrepareExpiry() => _expiry ??= PeerDeadline.CreateTimer(Time, static state => ((DeliveryTail)state!).Expire(), this);

    private void Reschedule()
    {
        _scheduled = null;
        Schedule();
    }

    // Only the child whose age comes first determines when to wake. While the head stays, no later publication and no
    // Applied can bring that nearer.
    private void Schedule()
    {
        if (_history is { PendingBytes: > 0 } pending && _scheduled == pending.FirstSequence)
        {
            return;
        }

        if (FirstAge() is not { } oldest)
        {
            _pending = false;
            _scheduled = null;
            _expiry?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        _scheduled = PendingBytes > 0 ? _history!.FirstSequence : null;
        Volatile.Write(ref _oldest, oldest);
        _pending = true;
        // Releasing a large prefix must not extend the next claim's lifetime.
        _expiry!.Change(PeerDeadline.TimerDelay(PeerTimeout - Time.GetElapsedTime(oldest)), Timeout.InfiniteTimeSpan);
    }

    // Under Writes: from when the age counts that ends a cursor first; null while none counts. No change is older than the
    // head, and no child was lost before the changes it had confirmed, so the ages of the others are looked up only when
    // the child that lacks the head loads or was not read.
    private long? FirstAge()
    {
        if (_history is { PendingBytes: > 0 } pending)
        {
            foreach (var cursor in _cursors)
            {
                if (cursor.Acknowledged < pending.FirstSequence && AgeCountsFrom(cursor) == pending.Oldest)
                {
                    return pending.Oldest;
                }
            }
        }

        long? first = null;
        foreach (var cursor in _cursors)
        {
            if (!(first <= cursor.CountsFrom) && AgeCountsFrom(cursor) is { } start && !(first <= start))
            {
                first = start;
            }
        }

        return first;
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
