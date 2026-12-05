using System.Runtime.CompilerServices;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Protection;

// Adapted from Garnet/Tsavorite (https://github.com/microsoft/garnet), the drain list of the class
// LightEpoch (BumpCurrentEpoch with an action, Drain) of
// libs/storage/Tsavorite/cs/src/core/Epochs/LightEpoch.cs at commit
// 3d104a76ec410499545bc7fb39d0e3168f8ee709; MIT licence, Copyright (c) Microsoft Corporation (see
// THIRD-PARTY-NOTICES.md).
//
// What the writes of one database retired and have not freed yet, and the freeing of it
// (docs/design/arena-protocol.md, "Deferred reclamation"). A write that replaces or deletes a root,
// grows a primary index or replaces a node of a secondary index first unlinks the old thing, so that no
// read that enters afterwards can reach it, and then retires it here, tagged with the current epoch of
// ReadEpochs. It is freed once no read that entered with that epoch or an earlier one is inside: an old
// root and the root of a deleted entity go back to the arena, the entry of a deleted entity to the free
// slots of the table of root entries, a replaced table of an index is let go of, and a replaced node of
// an index releases the references of its shared keys and goes back to the arena
// (docs/design/ordered-index.md, "The retired node"). Until then a retired root or node counts in
// ArenaCounters.RetiredBytes, a retired entry in RootTable.Count, and a retired table in IndexBytes.
//
// Only the thread that holds the lock of the writes calls it (Writes.WriteExecutor), because the arena,
// the table of root entries and the indexes take no lock and only that thread changes them; a read never
// frees. That thread looks at the reads after a publication once enough was retired since its last look
// (AfterWrite), and drains in DrainRetired, at the close and for a write the arena refused; the periodic
// maintenance worker drains a bounded safe prefix. When it looks, and what that bounds, is in the arena
// protocol. A write that will retire something reserves its place in the queue while it is prepared
// (Reserve), so that retiring it after its publication allocates nothing; the places are charged as the
// memory budget says (docs/design/storage-and-maintenance.md, "The memory budget"). An array a structure
// replaced or dropped while a read may hold it (a directory grown larger, a leaf of the text locator or a
// branch of its pages) is handed over to the budget and waits there, not in the queue, first in, first
// out as the queue (MemoryBudget, the arrays released after the reads). The publication after it, or the
// next look, tags it with the current epoch, and from then on it counts toward the next look as a thing
// retired does, with its bytes, and is released from the oldest as the queue is freed.
internal sealed class RetiredMemory
{
    // A bounded first allocation for maintenance. A nonempty queue is never copied by a step.
    private const int RelocationSeed = 4;

    private readonly ReadEpochs _epochs;

    private readonly Arena _arena;

    private readonly RootTable _roots;

    private readonly Action<int, int, int>? _beforePublishedTrim;

    // In the order they were retired, and so in the order of their epochs.
    private readonly RetiredQueue<RetiredItem> _items = new();

    // Only the FIFO head can be partial. A safe head stays safe across yields,
    // even when later publications enqueue younger items.
    private RootReclamation? _rootWork;

    private NodeReclamation _nodeWork;

    private bool _headActive;

    private bool _releaseHandle;

    // The things and the bytes retired since the last look, each array handed over counted as one thing
    // retired, a write that retired nothing counted as one thing while the count of such writes is armed,
    // and how many of each make a look (see the class).
    private readonly int _itemsPerLook;

    private readonly long _bytesPerLook;

    private int _itemsSinceLook;

    private long _bytesSinceLook;

    // Whether the last look left retired things or arrays handed over behind, which arms the count of the
    // writes that retire nothing until a look leaves nothing behind (docs/design/arena-protocol.md,
    // "Deferred reclamation, 16 November 2026", which explains this second trigger).
    private bool _leftBehind;

    // Whether anything was retired or handed over since the last publication (AfterWrite): by that
    // publication, or by a preparation before it, as an insert whose reservation grew a primary index.
    private bool _retiredSincePublication;

    // The epoch of the last thing retired.
    private long _newest;

    // The places reserved for things that writes prepared and not published yet will retire: while a
    // group is in the persistence step, later writes are prepared and published after it, in their order
    // (Writes.WriteCoordinator).
    private int _reserved;

    // For the tests of the engine: the queue of what was retired and the places reserved in it.
    internal RetiredQueue<RetiredItem> Items => _items;

    internal int ReservedPlaces => _reserved;

    // What the next write the arena refused runs at the first wait of its resolution, and on a child what
    // the next transaction its arena refused twice runs before its applier waits for the reads, for the
    // tests of the engine (EngineDatabase.ArmWaitSwitch); null when no test armed it, and only
    // a refused write or transaction loads it. The one field of this class written and read outside the
    // lock of the writes: a test arms it from its own thread and the waiter takes it before it waits,
    // outside every lock, so it is written with release semantics and taken by an interlocked exchange,
    // which runs it once.
    private Action? _waitSwitch;

    public RetiredMemory(ReadEpochs epochs, Arena arena, RootTable roots, Action<int, int, int>? beforePublishedTrim = null)
    {
        _epochs = epochs;
        _arena = arena;
        _roots = roots;
        _beforePublishedTrim = beforePublishedTrim;
        _itemsPerLook = epochs.SlotCount;
        _bytesPerLook = arena.SegmentSize;
    }

    // The budget of the arena, which a retired table is released into when it is freed.
    public MemoryBudget Budget => _arena.Budget;

    // The bytes of the retired tables of the primary indexes, counted as an index counts its table.
    public long IndexBytes { get; private set; }

    // Adds the ring of the queue, the arrays of the retired tables not freed yet, and the store of the arrays
    // released after the reads with the arrays that wait in it.
    public void ReportHeld(List<HeldArray> held)
    {
        _items.ReportHeld(held);
        Budget.ReportAfterReads(held, nameof(RetiredMemory));
        for (var index = 0; index < _items.Count; index++)
        {
            if (_items[index].Owner is IndexTable table)
            {
                table.ReportHeld(held, nameof(RetiredMemory));
            }
        }
    }

    // Under the writes lock: the full native slot sizes of pending physical relocations.
    public int RelocationBytes { get; private set; }

    // Makes room for one more retired thing beside those reserved before, so that retiring it after a
    // publication allocates nothing and cannot fail. Called before the publication; the reservation
    // ends when the thing is retired, or with Release for a write that is withdrawn.
    public void Reserve() => Reserve(1);

    // Makes room for that many more retired things, as Reserve does for one; nothing is reserved when the
    // managed heap cannot hold the room.
    public void Reserve(int places)
    {
        EnsureCapacity(_items.Count + _reserved + places);

        _reserved += places;
    }

    // Under the writes lock: charge the full new slot and reserve a FIFO place without copying
    // queued items. The charge follows the old slot at publication until it is actually freed.
    public bool TryReserveRelocated(int slotBytes = 0)
    {
        if (slotBytes > Arena.MaxBlockSize - RelocationBytes)
        {
            return false;
        }

        if (_items.Capacity == 0)
        {
            try
            {
                EnsureCapacity(RelocationSeed);
            }
            catch (Exception exception) when (exception is OutOfMemoryException or BudgetRefusedException)
            {
                return false;
            }
        }

        if (_items.Count + _reserved == _items.Capacity)
        {
            return false;
        }

        _reserved++;
        RelocationBytes += slotBytes;
        return true;
    }

    public void ReleaseRelocation(int slotBytes)
    {
        Release();
        RelocationBytes -= slotBytes;
    }

    // Gives back the place a write reserved and does not use, because it was withdrawn.
    public void Release() => Release(1);

    // Gives back that many places reserved and not used. The ring keeps its length.
    public void Release(int places) => _reserved -= places;

    private void EnsureCapacity(int needed) => _items.EnsureRoom(needed, _arena.Budget);

    // Retires the root a replace replaced: its blocks become retired in the arena (RootStorage.Retire).
    public void RetireRoot(RootLayout layout, ArenaAddress root) =>
        Add(RetiredKindEnum.Root, layout, root, default, RetireBlocks(layout, root));

    // Retires the root of a deleted entity and its entry, which stays counted until it is released.
    public void RetireDeleted(RootLayout layout, RootHandle handle, ArenaAddress root) =>
        Add(RetiredKindEnum.DeletedRoot, layout, root, handle, RetireBlocks(layout, root));

    // Retires the old slot after publishing a physical move. Its owner and other edges,
    // if any, belong to the replacement. The drain test can retire an already allocated
    // block without a copy reservation.
    public void RetireRelocated(ArenaAddress source, int reservedBytes = 0)
    {
        var slotBytes = _arena.Retire(source);
        RelocationBytes += slotBytes - reservedBytes;
        Add(RetiredKindEnum.RelocatedBlock, null, source, default, slotBytes);
    }

    // Retires a table of an index that a larger one replaced, with its bytes.
    public void RetireTable(object table, long bytes)
    {
        IndexBytes += bytes;
        Add(RetiredKindEnum.IndexTable, table, default, default, bytes);
    }

    // Retires a node of the index of the layout that a write replaced: its block becomes retired in the
    // arena, and it counts its slot and the text entries its shared keys name (NodeStorage.Retire).
    public void RetireNode(IndexLayout layout, ArenaAddress node) =>
        Add(RetiredKindEnum.IndexNode, layout, node, default, layout.NodeBytes + NodeStorage.Retire(_arena, layout, node));

    // After the publication of one position, or of one root of a load: looks when enough was counted
    // since the last look, a publication after which nothing was retired since the one before it
    // counting one thing while the last look left something behind (see the class). The arrays the
    // publication handed over are tagged and counted first, as the things it retired were.
    public void AfterWrite()
    {
        TagHandedOver();

        if (_leftBehind && !_retiredSincePublication)
        {
            _itemsSinceLook++;
        }

        _retiredSincePublication = false;

        if (_itemsSinceLook >= _itemsPerLook || _bytesSinceLook >= _bytesPerLook)
        {
            Drain(inspectPublishedTrim: _beforePublishedTrim);
        }
    }

    // Shares one horizon across fresh heads, and carries an already safe
    // partial head without a scan. The caller holds the writes lock.
    public int DrainStep(int workLimit, Action? beforeRootReclamationAllocation = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workLimit);

        // Each array handed over that is released is one unit of the work, as each retired thing freed is.
        var spent = Budget.HasAfterReadsStore ? ReleaseHandedOver(workLimit) : 0;

        long? safe = null;
        while (spent < workLimit && _items.Count != 0)
        {
            var item = _items.Peek();
            if (!_headActive)
            {
                safe ??= _epochs.Advance();
                if (item.Epoch > safe.Value)
                {
                    break;
                }

                if (_rootWork is null && item.Kind is RetiredKindEnum.Root or RetiredKindEnum.DeletedRoot)
                {
                    try
                    {
                        beforeRootReclamationAllocation?.Invoke();
                        _rootWork = new RootReclamation(_arena);
                    }
                    catch (OutOfMemoryException)
                    {
                        // No cursor or root has changed. Charge this attempt and
                        // leave the same FIFO head for a later turn.
                        return spent + 1;
                    }
                }
            }

            if (StepHead(item))
            {
                FinishHead();
            }

            spent++;
        }

        if (_items.Count == 0)
        {
            if (!WaitsForReads)
            {
                ForgetLook();
            }

            ReturnLentGrowth();

            if (spent < workLimit && CanTrimEmptyQueue())
            {
                TryTrimEmptyQueue();
                spent++;
            }
        }

        return spent;
    }

    // One unit belongs to the head: open its cursor, inspect one part, release
    // one slot or handle, or drop one managed table. No later item can bypass it.
    private bool StepHead(in RetiredItem item)
    {
        if (!_headActive)
        {
            switch (item.Kind)
            {
                case RetiredKindEnum.Root:
                case RetiredKindEnum.DeletedRoot:
                    _rootWork!.Start((RootLayout)item.Owner!, item.Address);
                    _headActive = true;
                    return false;

                case RetiredKindEnum.IndexNode:
                    _headActive = true;
                    return false;

                default:
                    Free(item);
                    return true;
            }
        }

        if (item.Kind == RetiredKindEnum.IndexNode)
        {
            return _nodeWork.Step(_arena, (IndexLayout)item.Owner!, item.Address);
        }

        if (_releaseHandle)
        {
            _roots.Release(item.Handle);
            return true;
        }

        if (!_rootWork!.Step())
        {
            return false;
        }

        _releaseHandle = item.Kind == RetiredKindEnum.DeletedRoot;
        return !_releaseHandle;
    }

    private void FinishHead()
    {
        _items.Dequeue();
        _nodeWork = default;
        _headActive = false;
        _releaseHandle = false;
    }

    private void ForgetLook()
    {
        _itemsSinceLook = 0;
        _bytesSinceLook = 0;
        _leftBehind = false;
        _retiredSincePublication = false;
    }

    // Frees every retired thing that no read in progress can reach without waiting.
    // Refusal to shrink the empty queue leaves its backing available for future retirements.
    public void Drain(Action<int, int, int>? inspectPublishedTrim = null)
    {
        if (DrainAndCanTrim())
        {
            TryTrimEmptyQueue(inspectPublishedTrim);
        }

        ReturnLentGrowth();
    }

    // After the admitted operations and protected reads have left, the close reports a
    // failure from the final drain. It frees the arena even when the drain fails.
    public void DrainAtClose(Action? beforeTrim)
    {
        Budget.ReleaseAllAfterReads();
        if (DrainAndCanTrim())
        {
            beforeTrim?.Invoke();
            TrimEmptyQueue();
        }
    }

    private bool DrainAndCanTrim()
    {
        if (Budget.HasAfterReadsStore)
        {
            ReleaseHandedOver(int.MaxValue);
        }

        // The count toward the next look starts here, after what this look tagged.
        _itemsSinceLook = 0;
        _bytesSinceLook = 0;

        if (_items.Count == 0)
        {
            _leftBehind = WaitsForReads;
            return false;
        }

        if (_headActive)
        {
            var partial = _items.Peek();
            while (!StepHead(partial))
            {
            }

            FinishHead();
        }

        if (_items.Count != 0)
        {
            var safe = _epochs.Advance();
            while (_items.Count != 0 && _items.Peek().Epoch <= safe)
            {
                Free(_items.Dequeue());
            }
        }

        _leftBehind = WaitsForReads;

        // The list keeps the capacity of its peak, 48 bytes a place, which reads held long can make
        // large: a read held for a second beside a million writes a second leaves a million places.
        // Once it is empty and its capacity is more than 64 looks' worth (8,192 places, 384 KiB with
        // 128 slots), it lets the places go, unless places are reserved for writes not published yet;
        // emptied, the trim releases its ring without copying any items. It grows again by doubling
        // before a publication (Reserve), when retiring needs it. The margin keeps an ordinary load, which holds
        // one or two looks' worth, from trimming and growing again: only a peak of 64 looks' worth
        // does, and its growth costs about as much as it retired.
        return CanTrimEmptyQueue();
    }

    // Whether anything waits for the reads: a retired thing in the queue, or an array handed over to the budget
    // (see the class). Inlined, as the checks it stands for were, so that a drain makes no call for it (JIT
    // listing at full optimization).
    private bool WaitsForReads
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _items.Count != 0 || Budget.HasAfterReads;
    }

    private bool CanTrimEmptyQueue() =>
        _items.Count == 0 && _reserved == 0 && _items.Capacity > 64 * _itemsPerLook;

    private void TryTrimEmptyQueue(Action<int, int, int>? inspectPublishedTrim = null)
    {
        try
        {
            inspectPublishedTrim?.Invoke(_items.Count, _reserved, _items.Capacity);
            TrimEmptyQueue();
        }
        catch (OutOfMemoryException)
        {
            // An allocation failure the trim met leaves the ring for reuse or a later trim.
        }
    }

    private void TrimEmptyQueue() => _items.TrimWhenEmpty(_arena.Budget);

    // Once the queue is empty and no place is reserved in it: a ring that grew while the reserve for one delete
    // was open goes back to the length it had before (Storage.Budgeting.RetiredQueue.ReturnLentGrowth).
    private void ReturnLentGrowth()
    {
        if (_items.Count == 0 && _reserved == 0)
        {
            _items.ReturnLentGrowth(_arena.Budget);
        }
    }

    // For a write the arena refused, under the lock of the writes: the epoch below which the reads
    // still inside could reach something of the arena retired so far, or 0 when none can, because
    // nothing of the arena is retired or no read that entered before the newest retirement is inside.
    // The write waits for those reads outside every lock (ReadEpochs.WaitForReadsBefore), so that a
    // drain after it frees everything retired up to now.
    public long ReadsToWaitFor()
    {
        TagHandedOver();

        if (!WaitsForReads)
        {
            return 0;
        }

        // A read that enters from now on announces an epoch after the newest tag.
        return _epochs.Advance() < _newest ? _newest + 1 : 0;
    }

    public bool HasReusableRootSlot()
    {
        for (var index = 0; index < _items.Count; index++)
        {
            ref readonly var item = ref _items[index];
            if (item.Kind == RetiredKindEnum.DeletedRoot && item.Handle.Generation < uint.MaxValue)
            {
                return true;
            }
        }

        return false;
    }

    // Arms the switch of the tests for a refused write (_waitSwitch): the next one runs the action once,
    // at the first wait of its resolution.
    public void ArmWaitSwitch(Action action) => Volatile.Write(ref _waitSwitch, action);

    // Runs the switch of the tests for a refused write once, when one is armed, outside every lock: for a
    // write at the first wait of its resolution (Writes.WriteCoordinator), and on a child for a transaction
    // its arena refused twice, once its applier knows it waits for the reads that hold retired memory and
    // before it waits (Child.Loading.ReceivedChanges.Apply).
    public void RunWaitSwitch()
    {
        if (_waitSwitch is not null)
        {
            Interlocked.Exchange(ref _waitSwitch, null)?.Invoke();
        }
    }

    // After the close, once no read and no write is in progress: forgets everything retired. The arena
    // is disposed with every block, retired ones included, and the retired tables are let go of.
    public void Clear()
    {
        _items.Clear();
        _reserved = 0;
        _rootWork?.Clear();
        _nodeWork = default;
        _headActive = false;
        _releaseHandle = false;
        IndexBytes = 0;
    }

    // Retires the blocks of the root and returns what it counts toward the next look: the slots of
    // its blocks, now retired, and those of the text entries it names (see the class).
    private long RetireBlocks(RootLayout layout, ArenaAddress root)
    {
        var before = _arena.Counters.RetiredBytes;
        var textBytes = RootStorage.Retire(_arena, layout, root);

        return _arena.Counters.RetiredBytes - before + textBytes;
    }

    // Retires a thing into the place its write reserved.
    private void Add(RetiredKindEnum kind, object? owner, ArenaAddress address, RootHandle handle, long bytes)
    {
        _newest = _epochs.Current;
        _items.Enqueue(new RetiredItem(kind, _newest, owner, address, handle, bytes));
        _reserved--;
        _itemsSinceLook++;
        _bytesSinceLook += bytes;
        _retiredSincePublication = true;
    }

    // The arrays handed over since the last tag wait for the reads of the current epoch, and of those that
    // wait, the oldest that no read inside can still hold are released, at most limit of them; returns how
    // many. With no array waiting the reads are not looked at, and the store, which holds only room then,
    // is let go (see the class).
    private int ReleaseHandedOver(int limit)
    {
        if (!Budget.HasAfterReads)
        {
            Budget.LetGoAfterReadsStore();
            return 0;
        }

        TagHandedOver();

        return Budget.ReleaseAfterReadsUpTo(_epochs.Advance(), limit);
    }

    // Tags the arrays handed over since the last tag with the current epoch, so that they wait for the reads
    // of that epoch, and counts them toward the next look as things retired, with their bytes; the newest
    // retirement is then now. It touches only the arrays not tagged yet, so it costs a comparison when
    // nothing was handed over (MemoryBudget.TagAfterReads).
    private void TagHandedOver()
    {
        var (arrays, bytes) = Budget.TagAfterReads(_epochs.Current);
        if (arrays == 0)
        {
            return;
        }

        _newest = _epochs.Current;
        _itemsSinceLook += arrays;
        _bytesSinceLook += bytes;
        _retiredSincePublication = true;
    }

    private void Free(in RetiredItem item)
    {
        switch (item.Kind)
        {
            case RetiredKindEnum.Root:
                RootStorage.Free(_arena, (RootLayout)item.Owner!, item.Address, reclaimingRetired: true);
                break;

            case RetiredKindEnum.DeletedRoot:
                RootStorage.Free(_arena, (RootLayout)item.Owner!, item.Address, reclaimingRetired: true);
                _roots.Release(item.Handle);
                break;

            case RetiredKindEnum.IndexNode:
                NodeStorage.Free(_arena, (IndexLayout)item.Owner!, item.Address);
                break;

            case RetiredKindEnum.RelocatedBlock:
                _arena.Free(item.Address);
                RelocationBytes -= (int)item.Bytes;
                break;

            default:
                (item.Owner as IndexTable)?.ReleaseBacking();
                IndexBytes -= item.Bytes;
                break;
        }
    }
}
