using System.Diagnostics;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Text;

namespace Moltaro.Lattice.Storage;

// The native memory of one database (milestone contract, "Native layout and allocation"; Q17,
// "Size classes and reusable slots" and "Empty-segment retention and release"). The arena
// obtains segments from the native allocator and divides each into regions of
// ArenaSegment.RegionSize bytes. Each region serves one size class and tracks its free slots, and
// the regions of a class that have a free slot are kept in a list, so that an allocation finds
// space without scanning the arena. Every block starts with a BlockHeader and is reached by its
// relative address, which the arena checks against its own metadata before it reads anything
// through it.
//
// The arena owns every segment it holds, in use or reserved. It obtains their native memory through
// its NativeAllocator and returns each segment's memory there exactly once, in one of two places:
// in Free, when a segment is left empty and the reserve has no room for it, and in Dispose, for
// everything still held. Whoever owns the arena disposes it: the database, when
// it closes and no read is in progress any more. The arena has no finalizer, so an arena that is
// never disposed keeps its native memory until the process ends.
//
// Memory. The arena charges the budget of its instance (Budget): a segment at its grant, with its
// object and its metadata arrays, before the native memory is obtained, until it is returned; the
// arrays of the segment table and the one root image of the ordinary writes (RootImage) by their
// bytes when they grow (docs/design/storage-and-maintenance.md, "The memory budget"). An arena made
// alone, in a test, has an unlimited budget of its own. Free and the release of a root slot tell the
// budget when space becomes reusable, which wakes a child that waits for memory.
//
// The states of a block. A block is free, prepared, live or retired. TryAllocatePrepared gives a
// prepared block, which no reader can reach, taken for a write that has not published it yet or held in
// the standing reserve of an index for no write, and Publish makes it live when a write publishes it. The
// arena of a master also holds blocks of the size of the index nodes for one delete, prepared ones that only
// a delete takes, with the reserve for one delete open (HoldNodeBlocks). Retire detaches a live
// block from its owner while reads may still reach it: a write that replaced or deleted its root
// retires the blocks of the old root, and frees them once the reads that could reach them have left
// (arena protocol, "Deferred reclamation, 16 November 2026"). Every kind is valid from its
// allocation until Free. A block is counted in exactly
// one place: a prepared block with its whole slot in PreparedBytes, a live one with its header and
// payload in LiveBytes and the rest of its slot in ClassSlackBytes, a retired one with its whole
// slot in RetiredBytes, and a block held for one delete with its whole slot in HeldBytes.
//
// Who uses the arena at the same time. The arena takes no lock. One thread at a time changes it, by
// TryAllocatePrepared, Publish, Retire and Free: in the database that is the thread
// that holds the lock of the writes (Engine.Writes.WriteCoordinator), which also prepares every write
// under that lock. Reads inside the protection of reads (Engine.Protection) call Header and Payload at
// the same time, for the blocks of the roots they reached, which are live or retired and
// are not freed while such a read is inside. Those read only the metadata of the block's own slot,
// region and segment, which no change of the arena alters while the block is allocated; a change for
// another block writes other bits of the same words and other elements of the same arrays, and a
// reader sees their old or their new value, either of which leaves the bit of its own block set. A
// grown segment table is a new array: a reader that still has the old one finds the same segments in
// it. A reader learns of a block only through the publication of a root, which is ordered after
// everything the arena wrote for that block (Engine.Entities.ChangePublisher says which store
// publishes).
internal sealed unsafe class Arena : IDisposable
{
    // The size of the first segment table: slot 0, which is never used, and three segments. The
    // table doubles when it is full.
    private const int FirstSegmentTableLength = 4;

    // The region number that names no region; see RegionNumber.
    private const long NoRegion = 0;

    private readonly int _segmentSize;

    private readonly int _regionsPerSegment;

    private readonly long _memoryLimit;

    private readonly long _nativeCapacityLimit;

    private readonly int _reserveLimit;

    private readonly NativeAllocator _allocator;
    private readonly TimeProvider? _collectionTime;
    private CollectionTails? _collectionTails;

    // The one root image of the ordinary writes of the arena (RootImage), charged at its length.
    private byte[] _rootImage = [];

    // The segments by their slot, which is the segment of an ArenaAddress; null where no segment
    // is held. Slot 0 is never used, so that no block has the address zero, which is null. With the
    // two arrays of slots below it is the directory of the arena, charged at its length.
    private ArenaSegment?[] _segments;

    // Slots of the table whose segment was freed, to be given to the next new segment. Its capacity
    // is kept at the length of the table, so that Free never allocates to push a slot.
    private int[] _freedSegmentSlots;
    private int _freedSegmentCount;

    // The slots of the reserved segments: completely empty, held for reuse. Its capacity is kept at
    // the length of the table, for the same reason.
    private int[] _reservedSegments;
    private int _reservedSegmentCount;

    // For each size class, the first of the regions that serve it and have a free slot. The lists
    // are linked through ArenaRegion.Previous and Next, so they take no memory of their own.
    private readonly long[] _regionsWithFreeSlot;

    // For the tests of the engine: the table of segments, slot 0 unused, and the first region with a free
    // slot of each size class.
    internal ReadOnlySpan<ArenaSegment?> Segments => _segments;

    internal ReadOnlySpan<long> RegionsWithFreeSlot => _regionsWithFreeSlot;

    // The blocks held for the index nodes of one delete, one entry for each size class that has a target
    // (HoldNodeBlocks); how many of those classes have their first index node and hold fewer blocks than their
    // target, so that Free tests one field for a block of a class that holds none, has no node yet or is whole;
    // and how many have had no index node allocated yet, so that an allocation tests one field for a node that
    // does not bring blocks.
    private HeldNodeBlocks[] _held = [];

    private int _heldShort;

    private int _heldWaiting;

    // For the tests of the engine: the blocks held for the index nodes of one delete, by size class.
    internal ReadOnlySpan<HeldNodeBlocks> HeldBlocks => _held;

    // The counters, the first of the free regions (the regions of the segments in use that serve no
    // class, linked in the same way), how many free regions and segments there are, the reserved ones
    // included, and the lowest slot of the table never given to a segment: what allocations and frees
    // change, on lines of their own (ArenaTally).
    private ArenaTally _tally = new() { NextUnusedSegmentSlot = 1 };

    private bool _disposed;

    // An arena made alone, by a test of the engine or the measurement program, with the settings and the
    // budget given; segments are obtained on demand, and ArenaOptions.MemoryLimit bounds its native
    // segments. Refuses null options with ArgumentNullException, and with ArgumentOutOfRangeException a
    // MemoryLimit smaller than one segment, a SegmentSize smaller than MaxBlockSize or not a whole
    // multiple of it, and a negative ReservedSegments.
    internal Arena(ArenaOptions options, MemoryBudget budget)
        : this(options, new NativeAllocator(), budget)
    {
    }

    // The same, with the allocator through which the arena obtains and returns the native memory of
    // its segments. Only a test of the engine passes another than NativeAllocator itself (exception
    // X3). The text table hashes with the seed 0 and knows no lock of the writes: an arena made alone
    // has no database around it.
    internal Arena(ArenaOptions options, NativeAllocator allocator, MemoryBudget budget)
        : this(options, allocator, textSeed: 0, writes: null, collectionTime: null, budget, limitsSegments: true)
    {
    }

    // The arena of a database: its text table hashes with the seed of the instance and, in a Debug
    // build, asserts at every change of a count that the thread holds the lock of the writes given. It
    // charges the budget of the instance, which bounds its native segments with everything else.
    internal Arena(ArenaOptions options, NativeAllocator allocator, ulong textSeed, Lock? writes, TimeProvider? collectionTime,
        MemoryBudget budget)
        : this(options, allocator, textSeed, writes, collectionTime, budget, limitsSegments: false)
    {
    }

    private Arena(ArenaOptions options, NativeAllocator allocator, ulong textSeed, Lock? writes, TimeProvider? collectionTime,
        MemoryBudget budget, bool limitsSegments)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SegmentSize, MaxBlockSize);

        if (options.SegmentSize % ArenaSegment.RegionSize != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ArenaOptions.SegmentSize), options.SegmentSize, $"The segment size has to be a whole multiple of {ArenaSegment.RegionSize} bytes.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.MemoryLimit, (long)options.SegmentSize);
        ArgumentOutOfRangeException.ThrowIfNegative(options.ReservedSegments);

        _segmentSize = options.SegmentSize;
        _regionsPerSegment = options.SegmentSize / ArenaSegment.RegionSize;
        _memoryLimit = options.MemoryLimit;
        _nativeCapacityLimit = options.NativeCapacityLimit ?? (limitsSegments ? options.MemoryLimit : long.MaxValue);
        _reserveLimit = options.ReservedSegments;
        _allocator = allocator;
        _collectionTime = collectionTime;
        Budget = budget;
        budget.Reserve(DirectoryBytes(FirstSegmentTableLength));
        _segments = new ArenaSegment?[FirstSegmentTableLength];
        _freedSegmentSlots = new int[FirstSegmentTableLength];
        _reservedSegments = new int[FirstSegmentTableLength];
        _regionsWithFreeSlot = new long[SizeClasses.Count];
        HashSeed = textSeed;
        Texts = new TextTable(this, textSeed, writes);
    }

    // The budget that every structure of the database charges: the instance's, or an unlimited one.
    public MemoryBudget Budget { get; }

    // Under the writes lock: the arena's one root image, at least length bytes long, grown when it
    // is shorter. A write whose image fits allocates none. The image is a workspace of the publishing
    // thread; no two threads place a root in an arena at the same time.
    public byte[] RootImage(int length)
    {
        if (_rootImage.Length < length)
        {
            var image = Budget.Allocate<byte>(length);
            var previous = _rootImage;
            _rootImage = image;
            Budget.Release(previous);
        }

        return _rootImage;
    }

    // The native segments the arena holds, in use or reserved.
    public int GrantedSegments => _tally.SegmentCount;

    // Adds the arrays of the segment table, the root image and the metadata arrays of each segment.
    public void ReportHeld(List<HeldArray> held)
    {
        held.Add(new HeldArray(nameof(Arena), typeof(ArenaSegment), _segments.Length));
        held.Add(new HeldArray(nameof(Arena), typeof(int), _freedSegmentSlots.Length));
        held.Add(new HeldArray(nameof(Arena), typeof(int), _reservedSegments.Length));
        if (_rootImage.Length != 0)
        {
            held.Add(new HeldArray(nameof(Arena), typeof(byte), _rootImage.Length));
        }

        foreach (var segment in _segments)
        {
            segment?.ReportHeld(held);
        }
    }

    // The text entries of the database, in this arena (see the class).
    public TextTable Texts { get; }

    // The instance's own seed for the text table and each derived collection lookup.
    public ulong HashSeed { get; }

    // The size of one segment in bytes, as the options gave it.
    public int SegmentSize => _segmentSize;

    // The configured instance limit, or the native limit for an isolated test arena.
    public long MemoryLimit => _memoryLimit;

    // The largest size class, header included. The largest payload is therefore MaxBlockSize
    // minus the 32-byte header, 65,504 bytes: the chunk payload of the milestone contract.
    public const int MaxBlockSize = 64 * 1024;

    // The size class of a block with this payload: the smallest class that holds the 32-byte
    // header and payloadLength bytes. The classes are those of the milestone contract: 16-byte
    // steps up to 1 KiB, 256-byte steps up to 4 KiB, then powers of two up to MaxBlockSize. A
    // payload of 0 is allowed; its block is 32 bytes, the smallest class. A negative length, or
    // one that does not fit MaxBlockSize with the header, is refused with
    // ArgumentOutOfRangeException.
    public static int BlockSizeFor(int payloadLength) =>
        SizeClasses.SizeOf(SizeClasses.IndexFor(payloadLength));

    // Allocates a block for payloadLength bytes of payload, in the size class BlockSizeFor gives.
    // It takes a free slot of that class, then a free region, then a reserved segment, and only
    // then a new segment. At the hard limit it may reclaim ready collection capacity for a
    // required allocation. A best-effort allocation can leave that capacity alone. A required
    // allocation of an index node that finds no free slot takes a block held for one delete before any
    // region or segment, while the reserve for one delete is open on its thread (HoldNodeBlocks), and the
    // first index node of a class that holds blocks for one delete is allocated together with them
    // (TryHoldBesideFirstNode).
    //
    // It writes the whole header, also in a reused slot: the root, the kind and the payload length
    // as given, every other field zero. It does not check the kind or the root. The payload is not
    // initialized: the caller writes every byte it later reads.
    //
    // Returns false when the required native segment and managed metadata cannot both fit.
    // A length that
    // BlockSizeFor refuses is refused in the same way, with ArgumentOutOfRangeException. An
    // OutOfMemoryException from the native allocator leaves no new prepared block. Any safe
    // collection capacity already returned to make room stays returned.
    //
    // The block is prepared: no reader can reach it, its whole slot counts in PreparedBytes, and nothing of it
    // in LiveBytes or ClassSlackBytes, until Publish makes it live.
    public bool TryAllocatePrepared(int payloadLength, BlockKindEnum kind, RootHandle root, out ArenaAddress address,
        bool required = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var sizeClass = SizeClasses.IndexFor(payloadLength);
        var header = new BlockHeader
        {
            Root = root,
            PayloadLength = (uint)payloadLength,
            Kind = kind,
        };

        if (_regionsWithFreeSlot[sizeClass] == NoRegion)
        {
            // A node of a delete with the reserve open takes a held block before any region or segment: the bytes
            // part of the reserve counts no segment (Budgeting.MemoryBudget.TryReserveWithinLimit).
            if (required && TryTakeHeld(sizeClass, header, out address))
            {
                return true;
            }

            if (!TryTakeRegion(sizeClass, required))
            {
                address = default;

                return false;
            }
        }

        address = TakePreparedSlot(sizeClass, header, _regionsWithFreeSlot[sizeClass]);

        if (_heldWaiting != 0 && kind == BlockKindEnum.IndexNode && !TryHoldBesideFirstNode(sizeClass, address, required))
        {
            address = default;

            return false;
        }

        return true;
    }

    // When a master's parts are made: the arena holds count blocks of the size class of a node with this payload
    // for the index nodes of one delete, or more when another entity type needs more of that class
    // (docs/design/storage-and-maintenance.md, "The reserve for one delete"). It allocates nothing then: the
    // first index node of the class is allocated together with them (TryHoldBesideFirstNode), and a block of
    // the class that is freed, once the class has that node, while it holds fewer than its target is held in
    // place of being freed (Free). A required allocation of an index node takes one back only while the
    // reserve for one delete is open on its thread, when its class has no free slot, before any region or
    // segment (TryAllocatePrepared). The count is 0 for a size a delete needs blocks of only once an entity
    // has members (TryRaiseHeld).
    public void HoldNodeBlocks(int payloadLength, int count)
    {
        Debug.Assert(count >= 0, "The blocks of one delete are counted.");

        var sizeClass = SizeClasses.IndexFor(payloadLength);
        var held = HeldIndexOf(sizeClass);

        // Called before any block is held and any node allocated, so a class waits for its first node from the
        // first call for it on; it counts as short of its target only from that node on (Hold, Unhold).
        if (held >= 0)
        {
            _held[held].Target = Math.Max(_held[held].Target, count);

            return;
        }

        _held = [.. _held, new HeldNodeBlocks { SizeClass = sizeClass, Target = count }];
        _heldWaiting++;
    }

    // Under the lock of the writes, when a delete can need more blocks of the class of this payload than it holds
    // (Engine.Entities.DeleteDemand): its target rises to the one given and the blocks come with it, from where any required
    // allocation takes them; added says how many. Blocks a delete took stay out and come back by Free as before. A class
    // without a node takes the target alone, and its first node brings the blocks. False, with nothing changed, when the
    // arena cannot hold them; an OutOfMemoryException of the native allocator changes nothing either.
    public bool TryRaiseHeld(int payloadLength, long target, out int added)
    {
        ref var held = ref _held[HeldIndexOf(SizeClasses.IndexFor(payloadLength))];
        var more = target - held.Target;

        added = 0;

        if (more <= 0)
        {
            return true;
        }

        if (target > int.MaxValue)
        {
            return false;
        }

        try
        {
            while (added < more && (!held.NodeAllocated || TryLinkAnother(ref held, required: true)))
            {
                held.Target++;
                added++;
            }

            return added == more;
        }
        finally
        {
            if (added < more)
            {
                Lower(ref held, added);
                added = 0;
            }
        }
    }

    // Takes back what TryRaiseHeld added, before anything else of the class changed.
    public void LowerHeld(int payloadLength, int added) => Lower(ref _held[HeldIndexOf(SizeClasses.IndexFor(payloadLength))], added);

    // The target and the blocks together, as they rose, so that a class is short of its target by as many as before.
    private void Lower(ref HeldNodeBlocks blocks, int count)
    {
        for (; count > 0; count--)
        {
            blocks.Target--;

            if (blocks.NodeAllocated)
            {
                Free(Unlink(ref blocks), holds: false);
            }
        }
    }

    // For TryAllocatePrepared, after it allocated an index node: when the node is the first of a class that
    // holds blocks for one delete, the class takes its held blocks up to its target together with it, from
    // free slots, regions and segments as any allocation does, so that every class that has a node holds
    // all its blocks. When they cannot all be had, the blocks this call took and the node go back to the
    // arena, not to the held blocks, and the node is refused as any allocation that does not fit: false, and
    // the class waits for its first node still. An OutOfMemoryException of the native allocator gives them
    // back too. A delete copies only nodes of a class its indexes use, so a class with no node yet is one no
    // delete needs.
    private bool TryHoldBesideFirstNode(int sizeClass, ArenaAddress node, bool required)
    {
        var held = HeldIndexOf(sizeClass);

        if (held < 0 || _held[held].NodeAllocated)
        {
            return true;
        }

        var taken = 0;

        try
        {
            while (_held[held].Count < _held[held].Target)
            {
                if (!TryLinkAnother(ref _held[held], required))
                {
                    GiveBackFirstNode(ref _held[held], taken, node);

                    return false;
                }

                taken++;
            }
        }
        catch
        {
            GiveBackFirstNode(ref _held[held], taken, node);
            throw;
        }

        _held[held].NodeAllocated = true;
        _heldWaiting--;

        return true;
    }

    // A new block joins those the class holds, from its free slots, a region or a segment; false when the arena has none.
    private bool TryLinkAnother(ref HeldNodeBlocks blocks, bool required)
    {
        var sizeClass = blocks.SizeClass;

        if (_regionsWithFreeSlot[sizeClass] == NoRegion && !TryTakeRegion(sizeClass, required))
        {
            return false;
        }

        var header = new BlockHeader { Kind = BlockKindEnum.IndexNode, PayloadLength = (uint)(SizeClasses.SizeOf(sizeClass) - BlockHeader.Size) };
        var address = TakePreparedSlot(sizeClass, header, _regionsWithFreeSlot[sizeClass]);

        _tally.PreparedBytes -= SizeClasses.SizeOf(sizeClass);
        Link(ref blocks, address);

        return true;
    }

    // For TryHoldBesideFirstNode, which cannot have every block of the class: the blocks it held, the last
    // ones linked, and the node are freed, past the held blocks, which would take them back.
    private void GiveBackFirstNode(ref HeldNodeBlocks blocks, int taken, ArenaAddress node)
    {
        for (; taken > 0; taken--)
        {
            Free(Unlink(ref blocks), holds: false);
        }

        Free(node, holds: false);
    }

    // For TryAllocatePrepared, when the class has no free slot for a required allocation, before any region or
    // segment: a block held for one delete, for an index node, while the reserve for one delete is open on
    // this thread. The block is prepared already; its slot leaves HeldBytes for PreparedBytes, and its header
    // is written whole, as that of a new block is. False when one of the three does not hold or the class
    // holds none.
    private bool TryTakeHeld(int sizeClass, in BlockHeader header, out ArenaAddress address)
    {
        address = default;

        var held = HeldIndexOf(sizeClass);

        if (held < 0 || _held[held].Count == 0 || header.Kind != BlockKindEnum.IndexNode || !Budget.IsReserveOpen)
        {
            return false;
        }

        address = Unhold(ref _held[held]);
        Header(address) = header;
        return true;
    }

    // A delete takes a block of a class, which is short of its target from the first one on.
    private ArenaAddress Unhold(ref HeldNodeBlocks blocks)
    {
        if (blocks.NodeAllocated && blocks.Count == blocks.Target)
        {
            _heldShort++;
        }

        return Unlink(ref blocks);
    }

    // The block linked first among the held blocks of a class leaves them, prepared still: its slot leaves
    // HeldBytes for PreparedBytes.
    private ArenaAddress Unlink(ref HeldNodeBlocks blocks)
    {
        var address = blocks.Head;
        var blockSize = SizeClasses.SizeOf(blocks.SizeClass);

        blocks.Head = MemoryMarshal.Read<ArenaAddress>(Payload(address));
        blocks.Count--;
        _tally.HeldBytes -= blockSize;
        _tally.PreparedBytes += blockSize;

        return address;
    }

    // For Free, while a class that has its first index node holds fewer blocks than its target: the block, of
    // such a class, is held for one delete in place of being freed. Its state leaves its counter as Free would
    // have it leave, it stays allocated and prepared, and its whole slot joins HeldBytes. False when its class
    // holds no blocks, has no node yet or is whole: before its first node a class holds nothing, and that node
    // brings all its blocks (TryHoldBesideFirstNode).
    private bool TryHold(ArenaSegment segment, int regionIndex, int slot, ArenaAddress address, bool prepared, bool retired)
    {
        ref var region = ref segment.Regions[regionIndex];
        var held = HeldIndexOf(region.SizeClass);

        if (held < 0 || !_held[held].NodeAllocated || _held[held].Count == _held[held].Target)
        {
            return false;
        }

        ref var header = ref *(BlockHeader*)(segment.Memory + address.Offset);
        var blockSize = SizeClasses.SizeOf(region.SizeClass);

        if (retired)
        {
            segment.SetRetired(regionIndex, slot, retired: false);
            _tally.RetiredBytes -= blockSize;
        }
        else if (prepared)
        {
            _tally.PreparedBytes -= blockSize;
        }
        else
        {
            RemoveLiveSlot(segment, ref region, blockSize, header.PayloadLength);
        }

        if (!prepared)
        {
            segment.SetPrepared(regionIndex, slot, prepared: true);
        }

        if (header.Kind != BlockKindEnum.IndexNode)
        {
            segment.AllocatedIndexNodes++;
        }

        Hold(ref _held[held], address);
        return true;
    }

    // A block comes back to a class short of its target, which is short no longer once it is whole.
    private void Hold(ref HeldNodeBlocks blocks, ArenaAddress address)
    {
        Link(ref blocks, address);

        if (blocks.NodeAllocated && blocks.Count == blocks.Target)
        {
            _heldShort--;
        }
    }

    // A prepared block of an index node, whose slot no counter holds, is held for one delete: an index node of
    // no root, linked first, with its whole slot in HeldBytes.
    private void Link(ref HeldNodeBlocks blocks, ArenaAddress address)
    {
        var blockSize = SizeClasses.SizeOf(blocks.SizeClass);

        Header(address) = new BlockHeader { Kind = BlockKindEnum.IndexNode, PayloadLength = (uint)(blockSize - BlockHeader.Size) };
        MemoryMarshal.Write(Payload(address), in blocks.Head);
        blocks.Head = address;
        blocks.Count++;
        _tally.HeldBytes += blockSize;
    }

    // The entry of the size class among the classes that hold blocks for one delete, -1 when it has none.
    private int HeldIndexOf(int sizeClass)
    {
        for (var index = 0; index < _held.Length; index++)
        {
            if (_held[index].SizeClass == sizeClass)
            {
                return index;
            }
        }

        return -1;
    }

    // The terms of relocation (docs/design/arena-protocol.md, "Reclamation and relocation"), defined here
    // once for this class and for Engine.Maintenance.AutomaticMaintenance:
    // - A coordinate numbers a region across the segments: (segment slot - 1) * regions per segment + region
    //   index (RelocationCoordinates), so that a cursor of maintenance holds a number, never a reference,
    //   and its walk stays bounded while the arena changes between turns.
    // - The extent of a sweep is the number of coordinates below the next unused segment slot when the sweep
    //   starts (RelocationRegionExtent). It includes the gaps where native segments were returned; a
    //   coordinate there names no segment.
    // - A vacancy is a region that may receive the block moved. By the region rule, for the classes below
    //   SizeClasses.FirstEvacuationClass, it is a region of an earlier segment already assigned to the size
    //   class of the block, with a block allocated and a free slot (HasRelocationVacancy, HasAssignedVacancy).
    //   By the segment rule, for the classes from FirstEvacuationClass, it is either such a region or an
    //   empty region, free and assigned to no class, in another segment in use that holds more live slot
    //   bytes than the source's, or as many and is lower (HasEvacuationVacancy); PrepareRelocatedCopy assigns
    //   an empty region to the class when it places the copy.
    //
    // Under the writes lock: checks again that the source may still move (RelocationSlots) and
    // that the selected destination is still a vacancy.
    public bool TryFindRelocationDestination(ArenaAddress source, long destination, out int sizeClass)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        sizeClass = 0;
        var segment = Locate(source, out var regionIndex, out var slot);
        if (destination == NoRegion || segment is null || segment.IsPrepared(regionIndex, slot) || segment.IsRetired(regionIndex, slot))
        {
            return false;
        }

        ref readonly var region = ref segment.Regions[regionIndex];
        sizeClass = region.SizeClass;
        if (RelocationSlots(segment, region) == 0)
        {
            return false;
        }

        if (sizeClass >= SizeClasses.FirstEvacuationClass)
        {
            return HasEvacuationVacancy(destination, sizeClass, source.Segment);
        }

        return (uint)SegmentSlotOf(destination) < source.Segment &&
            HasRelocationVacancy(SegmentSlotOf(destination), RegionIndexOf(destination), sizeClass);
    }

    // Under the writes lock: the extent of a sweep, for the arena as it is now (see the terms of
    // relocation, before TryFindRelocationDestination).
    public long RelocationRegionExtent => (long)(_tally.NextUnusedSegmentSlot - 1) * _regionsPerSegment;

    public int RelocationSlotsAt(long coordinate)
    {
        var (segment, region) = RelocationCoordinates(coordinate);
        return _segments[segment] is { } entry ? RelocationSlots(entry, entry.Regions[region]) : 0;
    }

    public ArenaAddress RelocationSlotAt(long coordinate, int slot, out int slots, out int sizeClass)
    {
        var (segment, region) = RelocationCoordinates(coordinate);
        slots = 0;
        sizeClass = 0;
        if (_segments[segment] is not { } entry)
        {
            return default;
        }

        ref var metadata = ref entry.Regions[region];
        slots = RelocationSlots(entry, metadata);
        sizeClass = metadata.SizeClass;
        if (slot >= slots || !entry.IsAllocated(region, slot) ||
            entry.IsPrepared(region, slot) || entry.IsRetired(region, slot))
        {
            return default;
        }

        var offset = region * ArenaSegment.RegionSize + slot * SizeClasses.SizeOf(sizeClass);
        return new ArenaAddress((uint)segment, (uint)offset);
    }

    // Reopen a pending source under the writes lock after an intervening turn or write.
    public bool IsRelocationSource(ArenaAddress source, int sizeClass, RootHandle owner, BlockKindEnum kind)
    {
        var segment = Locate(source, out var region, out var slot);
        if (segment is null || segment.Regions[region].SizeClass != sizeClass ||
            RelocationSlots(segment, segment.Regions[region]) == 0 || segment.IsPrepared(region, slot) || segment.IsRetired(region, slot))
        {
            return false;
        }

        ref readonly var header = ref *(BlockHeader*)(segment.Memory + source.Offset);
        return header.Root == owner && header.Kind == kind;
    }

    public long EarlierRelocationExtent(ArenaAddress source) => (long)(source.Segment - 1) * _regionsPerSegment;

    public long RelocationHead(int sizeClass, uint before)
    {
        var head = _regionsWithFreeSlot[sizeClass];
        return (uint)SegmentSlotOf(head) < before ? head : NoRegion;
    }

    public long RelocationVacancyAt(long coordinate, int sizeClass)
    {
        var (segment, region) = RelocationCoordinates(coordinate);
        return HasRelocationVacancy(segment, region, sizeClass) ? RegionNumber(segment, region) : NoRegion;
    }

    private (int Segment, int Region) RelocationCoordinates(long coordinate) =>
        ((int)(coordinate / _regionsPerSegment) + 1, (int)(coordinate % _regionsPerSegment));

    private bool HasRelocationVacancy(int segment, int region, int sizeClass)
    {
        if (_segments[segment] is not { } entry)
        {
            return false;
        }

        return HasAssignedVacancy(entry.Regions[region], sizeClass);
    }

    // The region is assigned to the size class, with a block allocated and a free slot: a vacancy by the
    // region rule, given an earlier segment (see the terms of relocation, before TryFindRelocationDestination).
    private static bool HasAssignedVacancy(in ArenaRegion region, int sizeClass) =>
        region.SizeClass == sizeClass && region.Allocated > 0 &&
        region.Allocated < ArenaSegment.RegionSize / SizeClasses.SizeOf(sizeClass);

    public long EvacuationVacancyAt(long coordinate, int sizeClass, uint source)
    {
        if (coordinate < 0)
        {
            // Inspect one hint under the same work charge as a coordinate.
            var head = _regionsWithFreeSlot[sizeClass];
            var hint = head != NoRegion ? head : _tally.FreeRegions;
            return HasEvacuationVacancy(hint, sizeClass, source) ? hint : NoRegion;
        }

        var (segment, region) = RelocationCoordinates(coordinate);
        var candidate = RegionNumber(segment, region);
        return HasEvacuationVacancy(candidate, sizeClass, source) ? candidate : NoRegion;
    }

    private bool HasEvacuationVacancy(long region, int sizeClass, uint source)
    {
        var target = (uint)SegmentSlotOf(region);
        if (target == source || _segments[target] is not { RegionsInUse: > 0 } segment)
        {
            return false;
        }

        ref readonly var metadata = ref segment.Regions[RegionIndexOf(region)];
        if (metadata.Allocated != 0 && !HasAssignedVacancy(metadata, sizeClass))
        {
            return false;
        }

        // At equal charge only the lower segment may receive the block. After
        // moving, the receiver is denser and the move cannot be reversed at rest.
        var sourceBytes = _segments[source]!.LiveSlotBytes;
        return segment.LiveSlotBytes > sourceBytes || (segment.LiveSlotBytes == sourceBytes && target < source);
    }

    private int RelocationSlots(ArenaSegment segment, in ArenaRegion region)
    {
        if (region.Live == 0)
        {
            return 0;
        }

        var slots = ArenaSegment.RegionSize / SizeClasses.SizeOf(region.SizeClass);
        if (region.Live * 2 < slots ||
            (region.SizeClass >= SizeClasses.FirstEvacuationClass && segment.LiveSlotBytes <= _segmentSize / 16 &&
                segment.AllocatedIndexNodes == 0))
        {
            return slots;
        }

        return 0;
    }

    // Under the same uninterrupted writes lock as the destination check. Copy only the bytes in use.
    public ArenaAddress PrepareRelocatedCopy(ArenaAddress source, int sizeClass, long region)
    {
        var header = Header(source);
        var payload = Payload(source);
        if (RegionAt(region).Allocated == 0)
        {
            // The relocation retirement is reserved and this exact active
            // region was checked under the same writes lock.
            RemoveFreeRegion(region);
            AssignRegion(sizeClass, region);
        }

        var destination = TakePreparedSlot(sizeClass, header, region);

        payload.CopyTo(Payload(destination));
        return destination;
    }

    private ArenaAddress TakePreparedSlot(int sizeClass, in BlockHeader header, long regionNumber)
    {
        var segmentSlot = SegmentSlotOf(regionNumber);
        var regionIndex = RegionIndexOf(regionNumber);
        var segment = _segments[segmentSlot]!;
        var blockSize = SizeClasses.SizeOf(sizeClass);
        var slotCount = ArenaSegment.RegionSize / blockSize;

        var slot = segment.TakeSlot(regionIndex, slotCount);

        if (segment.Regions[regionIndex].Allocated == slotCount)
        {
            Unlink(ref _regionsWithFreeSlot[sizeClass], regionNumber);
        }

        var offset = regionIndex * ArenaSegment.RegionSize + slot * blockSize;

        *(BlockHeader*)(segment.Memory + offset) = header;

        segment.SetPrepared(regionIndex, slot, prepared: true);
        if (header.Kind == BlockKindEnum.IndexNode)
        {
            segment.AllocatedIndexNodes++;
        }

        _tally.PreparedBytes += blockSize;
        return new ArenaAddress((uint)segmentSlot, (uint)offset);
    }

    // Makes a prepared block live, when a write publishes it: its slot leaves
    // PreparedBytes, its header and the payload length its header gives join LiveBytes, and the rest
    // of the slot ClassSlackBytes. It changes no byte of the block and allocates nothing, so it
    // cannot fail for a block that is prepared. An invalid address, or that of a block already freed,
    // is refused with ArgumentException, and a block that is not prepared with
    // InvalidOperationException, as is a header whose length exceeds the slot; then nothing changes.
    public void Publish(ArenaAddress address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out var regionIndex, out var slot) ?? throw NotABlock(address);

        if (!segment.IsPrepared(regionIndex, slot))
        {
            throw new InvalidOperationException($"The block at {address} is not prepared; only a prepared block is published.");
        }

        var blockSize = SizeClasses.SizeOf(segment.Regions[regionIndex].SizeClass);
        var payloadLength = ((BlockHeader*)(segment.Memory + address.Offset))->PayloadLength;

        if (payloadLength > blockSize - BlockHeader.Size)
        {
            throw LengthBeyondSlot(payloadLength, blockSize);
        }

        segment.SetPrepared(regionIndex, slot, prepared: false);
        segment.Regions[regionIndex].Live++;
        segment.LiveSlotBytes += blockSize;

        _tally.PreparedBytes -= blockSize;
        _tally.LiveBytes += BlockHeader.Size + payloadLength;
        _tally.ClassSlackBytes += blockSize - BlockHeader.Size - payloadLength;
    }

    // Retires a live block, when the write that replaced or deleted its owner is published: the block
    // stays allocated and valid, and its bytes stay as they are, so a read that reached it before
    // goes on reading it, but it belongs to no owner any more. Its header and payload length leave
    // LiveBytes and the rest of its slot ClassSlackBytes, and its whole slot joins RetiredBytes, until
    // Free. Returns the size of the retired slot. It changes no byte of the block and allocates nothing,
    // so it cannot fail for a live block. An invalid address, or that of a block already freed, is refused
    // with ArgumentException; a block that is prepared or already retired with InvalidOperationException,
    // as is a header whose length exceeds the slot; then nothing changes.
    public int Retire(ArenaAddress address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out var regionIndex, out var slot) ?? throw NotABlock(address);

        if (segment.IsPrepared(regionIndex, slot) || segment.IsRetired(regionIndex, slot))
        {
            throw new InvalidOperationException($"The block at {address} is not live; only a live block is retired.");
        }

        ref var region = ref segment.Regions[regionIndex];
        var blockSize = SizeClasses.SizeOf(region.SizeClass);
        var payloadLength = ((BlockHeader*)(segment.Memory + address.Offset))->PayloadLength;

        if (payloadLength > blockSize - BlockHeader.Size)
        {
            throw LengthBeyondSlot(payloadLength, blockSize);
        }

        segment.SetRetired(regionIndex, slot, retired: true);
        RemoveLiveSlot(segment, ref region, blockSize, payloadLength);
        _tally.RetiredBytes += blockSize;
        return blockSize;
    }

    // Whether the address is that of a prepared block: valid, and not published since its
    // allocation. Nothing is read through the address to decide this.
    public bool IsPrepared(ArenaAddress address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out var regionIndex, out var slot);

        return segment is not null && segment.IsPrepared(regionIndex, slot);
    }

    // Returns the block's slot to its region, where the next allocation of its class can reuse it.
    // A region left without blocks returns to its segment. A segment left empty enters the reserve
    // when the reserve has room, and is otherwise returned to the allocator inside this call.
    // An invalid address, or that of a block already freed, is
    // refused with ArgumentException before anything is read through it.
    //
    // A live block makes LiveBytes and ClassSlackBytes lose what its header says, because the arena
    // keeps no length of its own. A header whose length exceeds the capacity of the slot is refused
    // with InvalidOperationException, as Payload refuses it, and the block stays allocated. A length
    // within the slot that differs from the one given at allocation shifts bytes between the two
    // counters, and their sum stays right; a caller does not write the length through the header.
    // A prepared block, one of a write that was
    // abandoned, makes PreparedBytes lose its whole slot, and a retired block RetiredBytes.
    //
    // A block of a size class that has its first index node and holds fewer blocks for one delete than its
    // target is held in place of being freed (HoldNodeBlocks): it leaves its counter in the same way, stays
    // allocated, prepared, and its whole slot joins HeldBytes.
    public void Free(ArenaAddress address) => Free(address, holds: true);

    // Free, where the block is held for one delete when holds is true and its class is short of its target, and
    // never when holds is false.
    private void Free(ArenaAddress address, bool holds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out var regionIndex, out var slot) ?? throw NotABlock(address);
        ref var region = ref segment.Regions[regionIndex];
        var sizeClass = region.SizeClass;
        var blockSize = SizeClasses.SizeOf(sizeClass);
        ref readonly var header = ref *(BlockHeader*)(segment.Memory + address.Offset);
        var payloadLength = header.PayloadLength;
        var prepared = segment.IsPrepared(regionIndex, slot);
        var retired = segment.IsRetired(regionIndex, slot);

        if (!prepared && !retired && payloadLength > blockSize - BlockHeader.Size)
        {
            throw LengthBeyondSlot(payloadLength, blockSize);
        }

        // A class short of the blocks held for one delete takes the block first (HoldNodeBlocks).
        if (holds && _heldShort != 0 && TryHold(segment, regionIndex, slot, address, prepared, retired))
        {
            return;
        }

        var slotCount = ArenaSegment.RegionSize / blockSize;
        var wasFull = region.Allocated == slotCount;
        var regionNumber = RegionNumber((int)address.Segment, regionIndex);

        segment.ReturnSlot(regionIndex, slot);
        if (header.Kind == BlockKindEnum.IndexNode)
        {
            segment.AllocatedIndexNodes--;
        }

        if (prepared)
        {
            segment.SetPrepared(regionIndex, slot, prepared: false);
            _tally.PreparedBytes -= blockSize;
        }
        else if (retired)
        {
            segment.SetRetired(regionIndex, slot, retired: false);
            _tally.RetiredBytes -= blockSize;
        }
        else
        {
            RemoveLiveSlot(segment, ref region, blockSize, payloadLength);
        }

        if (region.Allocated > 0)
        {
            // A full region has a free slot again and joins the regions of its class that have one.
            if (wasFull)
            {
                PushFront(ref _regionsWithFreeSlot[sizeClass], regionNumber);
                Budget.NoteReusable();
            }

            return;
        }

        // The region lost its last block. It was among the regions of its class with a free slot,
        // unless its only slot was the one just freed.
        if (!wasFull)
        {
            Unlink(ref _regionsWithFreeSlot[sizeClass], regionNumber);
        }

        ReturnRegion((int)address.Segment, segment, regionIndex);
        Budget.NoteReusable();
    }

    private void RemoveLiveSlot(ArenaSegment segment, ref ArenaRegion region, int blockSize, uint payloadLength)
    {
        region.Live--;
        segment.LiveSlotBytes -= blockSize;
        _tally.LiveBytes -= BlockHeader.Size + payloadLength;
        _tally.ClassSlackBytes -= blockSize - BlockHeader.Size - payloadLength;
    }

    // Under the writes lock: reads a header only while its slot is live.
    // A retired physical copy is readable under an epoch but cannot own a move.
    public bool TryReadLiveHeader(ArenaAddress address, out BlockHeader header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var segment = Locate(address, out var region, out var slot);
        if (segment is null || segment.IsPrepared(region, slot) || segment.IsRetired(region, slot))
        {
            header = default;
            return false;
        }

        header = *(BlockHeader*)(segment.Memory + address.Offset);
        return true;
    }

    // A reference to the header of a valid block, in native memory. It refers to the block only
    // until the block is freed or moved or the arena is disposed, and it must not leave the
    // protected scope in which it was obtained (arena protocol, "Lock and lifetime order").
    // ArgumentException when the address is not that of a block of this arena that is allocated and not
    // freed, which is decided without reading through the address; the null address never is one.
    public ref BlockHeader Header(ArenaAddress address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out _, out _) ?? throw NotABlock(address);

        return ref *(BlockHeader*)(segment.Memory + address.Offset);
    }

    // The payload of a valid block, in native memory: the header's PayloadLength bytes after the
    // header, never beyond the capacity of the slot. The span has the same lifetime as the
    // reference Header returns. ArgumentException when Header refuses the address;
    // InvalidOperationException when the header's length exceeds the capacity of the slot, before
    // any byte of the payload is reached.
    public Span<byte> Payload(ArenaAddress address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var segment = Locate(address, out var regionIndex, out _) ?? throw NotABlock(address);
        var block = segment.Memory + address.Offset;
        var blockSize = SizeClasses.SizeOf(segment.Regions[regionIndex].SizeClass);
        var payloadLength = ((BlockHeader*)block)->PayloadLength;

        // The length comes from memory a caller may have written; it is checked against the
        // capacity the allocator knows before a span is made over it.
        if (payloadLength > blockSize - BlockHeader.Size)
        {
            throw LengthBeyondSlot(payloadLength, blockSize);
        }

        return new Span<byte>(block + BlockHeader.Size, (int)payloadLength);
    }

    internal CollectionTails? CollectionTails => _collectionTails;

    internal CollectionTails TrackCollectionTails() =>
        _collectionTails ??= new CollectionTails(this, _collectionTime ?? TimeProvider.System);

    internal void ReleaseCollectionTail() => _collectionTails?.ReleaseOne();

    internal bool HasReadyCollectionBytes(long bytes) => _collectionTails?.HasReadyBytes(bytes) == true;

    // Under Writes and after the old reader epoch. The cold block keeps its
    // allocation and class but is neither reachable from a live lookup nor
    // available to ordinary allocation or relocation.
    internal int CoolRetiredLookupSlot(ArenaAddress lookup, ArenaAddress address)
    {
        var segment = Locate(address, out var region, out var slot) ?? throw NotABlock(address);
        ref readonly var header = ref Header(address);
        var bytes = SizeClasses.SizeOf(segment.Regions[region].SizeClass);
        if (!segment.IsRetired(region, slot) || header.Parent != lookup ||
            header.Kind != BlockKindEnum.Chunk || header.Flags != BlockHeader.LookupSlotsFlag ||
            header.PayloadLength != bytes - BlockHeader.Size)
        {
            throw new InvalidOperationException("Only the epoch-safe slot of its exact lookup can become reusable.");
        }

        segment.SetRetired(region, slot, retired: false);
        segment.SetPrepared(region, slot, prepared: true);
        _tally.RetiredBytes -= bytes;
        _tally.PreparedBytes += bytes;
        RestoreColdLookupSlot(address);
        return bytes - BlockHeader.Size;
    }

    internal void RewriteColdLookupSlot(ArenaAddress address, ArenaAddress parent, uint offset, uint layoutVersion)
    {
        ref var header = ref Header(address);
        header.Parent = parent;
        header.DescriptorOffset = offset;
        header.LayoutVersion = layoutVersion;
        header.Kind = BlockKindEnum.Chunk;
        header.Flags = BlockHeader.LookupSlotsFlag;
    }

    internal void RestoreColdLookupSlot(ArenaAddress address)
    {
        ref var header = ref Header(address);
        header.Parent = default;
        header.DescriptorOffset = 0;
        header.Kind = BlockKindEnum.ColdLookupSlots;
        header.Flags = 0;
    }

    internal ArenaAddress ColdLookupLink(ArenaAddress address) => MemoryMarshal.Read<ArenaAddress>(Payload(address));

    internal void SetColdLookupLink(ArenaAddress address, ArenaAddress next) => MemoryMarshal.Write(Payload(address), in next);

    // At the hard limit: a same-class slot is immediately useful. For a
    // different class, the whole region must be returnable. Only its first
    // occupied slot may nominate it, so a region is inspected at most once.
    internal bool CanReleaseColdLookupForPressure(ArenaAddress address, int neededClass, out bool clearRegion)
    {
        var segment = Locate(address, out var region, out var slot) ?? throw NotABlock(address);
        var sizeClass = segment.Regions[region].SizeClass;
        clearRegion = sizeClass != neededClass;
        if (!clearRegion)
        {
            return true;
        }

        if (!segment.IsFirstAllocated(region, slot))
        {
            return false;
        }

        var size = SizeClasses.SizeOf(sizeClass);
        var regionStart = segment.Memory + region * ArenaSegment.RegionSize;
        for (var index = 0; index < ArenaSegment.RegionSize / size; index++)
        {
            if (segment.IsAllocated(region, index) &&
                (!segment.IsPrepared(region, index) || segment.IsRetired(region, index) ||
                 ((BlockHeader*)(regionStart + index * size))->Kind != BlockKindEnum.ColdLookupSlots))
            {
                return false;
            }
        }

        return true;
    }

    internal static long RegionOf(ArenaAddress address) =>
        RegionNumber((int)address.Segment, (int)(address.Offset / ArenaSegment.RegionSize));

    // Tests take this snapshot under Writes; ordinary engine paths read no audit rows.
    internal CollectionSlotOwnership[] CollectionSlotOwnershipForTest() => _collectionTails?.Snapshot() ?? [];

    // The counters as they stand at the moment of the call.
    public ArenaCounters Counters
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return new ArenaCounters(
                LiveBytes: _tally.LiveBytes,
                ClassSlackBytes: _tally.ClassSlackBytes,
                PreparedBytes: _tally.PreparedBytes,
                RetiredBytes: _tally.RetiredBytes,
                HeldBytes: _tally.HeldBytes,
                FreeRegions: _tally.FreeRegionCount,
                ReservedSegments: _reservedSegmentCount,
                Segments: _tally.SegmentCount);
        }
    }

    // Frees every segment, the reserve included. Afterwards every other instance member throws
    // ObjectDisposedException, and a second call does nothing.
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        for (var slot = 1; slot < _segments.Length; slot++)
        {
            if (_segments[slot] is { } segment)
            {
                _segments[slot] = null;
                ReleaseSegment(segment);
            }
        }

        _collectionTails = null;
    }

    // A region number names a region of any segment: the slot of the segment in the high 32 bits,
    // the index of the region in the low 32 bits. No segment has slot 0, so the number 0 names no
    // region and serves as the end of a list.
    private static long RegionNumber(int segmentSlot, int regionIndex) =>
        ((long)segmentSlot << 32) | (uint)regionIndex;

    private static int SegmentSlotOf(long regionNumber) => (int)(regionNumber >> 32);

    private static int RegionIndexOf(long regionNumber) => (int)regionNumber;

    private static ArgumentException NotABlock(ArenaAddress address) =>
        new($"The address {address} is not that of an allocated block of this arena.", nameof(address));

    private static InvalidOperationException LengthBeyondSlot(uint payloadLength, int blockSize) =>
        new($"The header gives a payload of {payloadLength} bytes, more than the {blockSize - BlockHeader.Size} bytes its slot holds.");

    // Finds the allocated block an address names: its segment, the index of its region and its
    // slot in the region; null when the address names none. It reads only the allocator's
    // metadata, never the memory the address points to, and takes the same few steps for every
    // address: the segment by its slot, the region by the offset, the slot by the class of the
    // region, and the slot's bit.
    private ArenaSegment? Locate(ArenaAddress address, out int regionIndex, out int slot)
    {
        regionIndex = 0;
        slot = 0;
        var directory = Volatile.Read(ref _segments);

        if (address.Segment >= (uint)directory.Length || address.Offset >= (uint)_segmentSize)
        {
            return null;
        }

        // Slot 0 of the table never holds a segment, so the null address fails here.
        var segment = directory[address.Segment];

        if (segment is null)
        {
            return null;
        }

        regionIndex = (int)(address.Offset / ArenaSegment.RegionSize);

        // The class of a region that serves none is the one it served last, or 0 for a region never
        // used; any class gives a slot within the region's bits, and every bit of such a region is
        // clear, so the bit refuses its offsets. The bit of an offset in the tail of a region, too
        // short for a slot, is clear as well.
        var blockSize = SizeClasses.SizeOf(segment.Regions[regionIndex].SizeClass);
        var (slotInRegion, remainder) = Math.DivRem((int)(address.Offset % ArenaSegment.RegionSize), blockSize);

        // An offset inside a slot names no block.
        if (remainder != 0)
        {
            return null;
        }

        slot = slotInRegion;

        return segment.IsAllocated(regionIndex, slot) ? segment : null;
    }

    // Gives the class a region, so that it has one with a free slot: a free region, else the first
    // region of a reserved segment, else the first region of a new segment. False when none of them
    // is there, a new segment would exceed the memory limit, and no ready collection capacity
    // can make the allocation fit. Only the hard limit can reclaim such capacity.
    private bool TryTakeRegion(int sizeClass, bool required)
    {
        long regionNumber;

        if (_tally.FreeRegions != NoRegion)
        {
            regionNumber = _tally.FreeRegions;
            RemoveFreeRegion(regionNumber);
        }
        else if (_reservedSegmentCount > 0)
        {
            regionNumber = PutInUse(_reservedSegments[--_reservedSegmentCount]);
        }
        else if (TryObtainSegment(out var segment))
        {
            regionNumber = PutInUse(segment);
        }
        else
        {
            // A returned region is now either free, in reserve, or has
            // reduced SegmentCount. A same-class return already made a slot.
            return required && _collectionTails?.ReleaseForPressure(sizeClass) == true &&
                (_regionsWithFreeSlot[sizeClass] != NoRegion || TryTakeRegion(sizeClass, required: false));
        }

        AssignRegion(sizeClass, regionNumber);
        return true;
    }

    private void AssignRegion(int sizeClass, long regionNumber)
    {
        var segment = _segments[SegmentSlotOf(regionNumber)]!;
        segment.Regions[RegionIndexOf(regionNumber)].SizeClass = (byte)sizeClass;
        segment.RegionsInUse++;
        PushFront(ref _regionsWithFreeSlot[sizeClass], regionNumber);
    }

    // Obtains a new segment through the allocator, puts it into the table and returns its slot: the
    // slot of a segment freed before when there is one, so that the table does not grow with the
    // number of segments ever obtained. False, with nothing obtained, when a new segment would pass
    // the native limit or the budget cannot hold the grant with its metadata, which is charged
    // before the segment is made. Everything that can fail comes first: growing the table, the
    // segment's metadata and its native memory. A table that grew stays, charged, for the next
    // segment; otherwise a failure leaves the arena as it was and holds nothing it obtained.
    private bool TryObtainSegment(out int slot)
    {
        var reuseSlot = _freedSegmentCount > 0;
        slot = reuseSlot ? _freedSegmentSlots[_freedSegmentCount - 1] : _tally.NextUnusedSegmentSlot;
        if ((_tally.SegmentCount + 1L) * _segmentSize > _nativeCapacityLimit ||
            (slot == _segments.Length && !TryGrowSegmentTable()))
        {
            return false;
        }

        // Within the limit also while the reserve for one delete is open: its part counts no segment.
        var grant = GrantBytes;
        if (!Budget.TryReserveWithinLimit(grant))
        {
            return false;
        }

        ArenaSegment segment;
        try
        {
            segment = new ArenaSegment(_segmentSize, _allocator);
        }
        catch
        {
            Budget.Release(grant);
            throw;
        }

        _segments[slot] = segment;
        if (reuseSlot)
        {
            _freedSegmentCount--;
        }
        else
        {
            _tally.NextUnusedSegmentSlot++;
        }

        _tally.SegmentCount++;
        return true;
    }

    // Doubles the segment table, and with it the capacity of the two arrays of slots, which can never
    // hold more slots than the table has. The three new arrays are charged before they are made. A
    // reader that still has the old table finds the same segments in it, so the old table keeps its
    // charge until the reads that could hold it have left (MemoryBudget.ReleaseAfterReads); room for it
    // there is made first. Only the publishing thread reads the two arrays of slots, so the old ones are
    // released once the new ones are in place.
    private bool TryGrowSegmentTable()
    {
        var length = _segments.Length * 2;
        var bytes = DirectoryBytes(length);
        // Within the limit also while the reserve for one delete is open, the room in the store included: its
        // part counts no segment.
        if (!Budget.TryReserveAfterReadsWithinLimit(1) || !Budget.TryReserveWithinLimit(bytes))
        {
            return false;
        }

        ArenaSegment?[] grown;
        int[] freed;
        int[] reserved;
        try
        {
            grown = new ArenaSegment?[length];
            freed = new int[length];
            reserved = new int[length];
        }
        catch
        {
            Budget.Release(bytes);
            throw;
        }

        Array.Copy(_segments, grown, _segments.Length);
        Array.Copy(_freedSegmentSlots, freed, _freedSegmentCount);
        Array.Copy(_reservedSegments, reserved, _reservedSegmentCount);
        var previous = _segments;
        _segments = grown;
        _freedSegmentSlots = freed;
        _reservedSegments = reserved;
        Budget.Release(2 * MemoryBudget.ArrayBytes<int>(previous.Length));
        Budget.ReleaseAfterReads(previous);
        return true;
    }

    // What one native grant charges: its native bytes, the segment object and its metadata arrays.
    private long GrantBytes => _segmentSize + ArenaSegment.ObjectBytes + ArenaSegment.MetadataBytes(_regionsPerSegment);

    // The three arrays of the directory at a length.
    private static long DirectoryBytes(int length) =>
        MemoryBudget.ArrayBytes<ArenaSegment?>(length) + 2 * MemoryBudget.ArrayBytes<int>(length);

    // An empty segment, new or from the reserve, goes into use: every region but the first becomes a
    // free region, and the first is returned for the class that needs it.
    private long PutInUse(int segmentSlot)
    {
        for (var regionIndex = _regionsPerSegment - 1; regionIndex > 0; regionIndex--)
        {
            AddFreeRegion(RegionNumber(segmentSlot, regionIndex));
        }

        return RegionNumber(segmentSlot, 0);
    }

    // A region that lost its last block returns to its segment and becomes a free region. When it
    // was the segment's last region in use, the segment is empty: its regions leave the free
    // regions, and the segment enters the reserve when the reserve has room and is freed otherwise.
    private void ReturnRegion(int segmentSlot, ArenaSegment segment, int regionIndex)
    {
        segment.RegionsInUse--;

        if (segment.RegionsInUse > 0)
        {
            AddFreeRegion(RegionNumber(segmentSlot, regionIndex));

            return;
        }

        // Every other region of an empty segment is a free region.
        for (var other = 0; other < _regionsPerSegment; other++)
        {
            if (other != regionIndex)
            {
                RemoveFreeRegion(RegionNumber(segmentSlot, other));
            }
        }

        if (_reservedSegmentCount < _reserveLimit)
        {
            _reservedSegments[_reservedSegmentCount++] = segmentSlot;

            return;
        }

        // Nothing refers to the segment any more: no block, no list and, after this, no slot of the
        // table. Its native memory goes back to the allocator, and its slot to the next new segment.
        _segments[segmentSlot] = null;
        _freedSegmentSlots[_freedSegmentCount++] = segmentSlot;
        _tally.SegmentCount--;
        ReleaseSegment(segment);
    }

    // Returns the native memory of a segment and releases its grant with its metadata.
    private void ReleaseSegment(ArenaSegment segment)
    {
        segment.Release(_allocator);
        Budget.Release(GrantBytes);
    }

    private void AddFreeRegion(long regionNumber)
    {
        PushFront(ref _tally.FreeRegions, regionNumber);
        _tally.FreeRegionCount++;
    }

    private void RemoveFreeRegion(long regionNumber)
    {
        Unlink(ref _tally.FreeRegions, regionNumber);
        _tally.FreeRegionCount--;
    }

    private ref ArenaRegion RegionAt(long regionNumber) =>
        ref _segments[SegmentSlotOf(regionNumber)]!.Regions[RegionIndexOf(regionNumber)];

    // Puts a region that is in no list at the front of the list that starts at first.
    private void PushFront(ref long first, long regionNumber)
    {
        ref var region = ref RegionAt(regionNumber);

        region.Previous = NoRegion;
        region.Next = first;

        if (first != NoRegion)
        {
            RegionAt(first).Previous = regionNumber;
        }

        first = regionNumber;
    }

    // Takes a region out of the list that starts at first, wherever it is in it.
    private void Unlink(ref long first, long regionNumber)
    {
        ref var region = ref RegionAt(regionNumber);

        if (region.Previous == NoRegion)
        {
            first = region.Next;
        }
        else
        {
            RegionAt(region.Previous).Next = region.Next;
        }

        if (region.Next != NoRegion)
        {
            RegionAt(region.Next).Previous = region.Previous;
        }

        region.Previous = NoRegion;
        region.Next = NoRegion;
    }
}
