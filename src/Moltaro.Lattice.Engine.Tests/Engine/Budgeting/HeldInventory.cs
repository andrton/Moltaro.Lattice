using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Binding;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Memory;
using MasterLocks = Moltaro.Lattice.Engine.Locks.AdvisoryLocks;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

// The independent inventory of what an instance holds, beside the charge of its budget: the native
// grants with their segment objects, which the allocator counts, and the arrays that the structures
// report, each sized by the layout of a 64-bit runtime (RuntimeLayout) and never by the budget. At a point of
// rest — no write, no child transaction, no forwarded request and no batch builder alive — the
// charge is exactly that inventory and the headroom. While a builder or a write is alive, the charge
// lies between the inventory with the headroom and that sum with the estimates in flight.
//
// The owner of a held array is the name of the type of the structure that reports it. Structures
// names every structure that may report one, so a structure added later without a case here fails
// the inventory tests that check the owners.
internal static class HeldInventory
{
    public static readonly IReadOnlyList<string> Structures =
    [
        "Arena", "RootTable", "PrimaryIndex", "SecondaryIndex", "OrderedTree", "TextTable", "CollectionTails", "ChargedSet",
        "RetiredQueue", "RetiredMemory", "OperationReceipts", "UnsavedChanges",
        "ChangePublisher", "FrameConnection", "TransferBuffer", "RootFramer", "BlockImport", "ReceivedChanges", "MessageAssembler",

        // The arrays a request a child forwards and its call hold beside its body, while it is not released.
        "OutgoingMessage", "ForwardedCall",

        // The import a master holds from its open: memory of the master, not of a connection, whose import
        // reports as BlockImport.
        "WriteExecutor",

        // The array a test holds through EngineDatabase.HoldBudgetBacking.
        "HeldBudgetBacking",
    ];

    // What the first addition to a batch reserves beside its member: the objects of its builder and the base
    // of the write unit the batch becomes (BatchInputCharge).
    public const long BuilderEstimate = BatchInputCharge.PerBuilderBytes + BatchInputCharge.PerUnitBytes;

    public static long ArrayBytes(HeldArray array) => RuntimeLayout.ArrayBytes(array.ElementType, array.Length);

    // The arrays of a table of a primary index of 2^bucketBits buckets (IndexTable): a main array of
    // eight words a bucket and seven words of alignment, and one overflow page of a sixteenth of the
    // buckets, at least one, in a directory of one page.
    public static long TableBytes(int bucketBits)
    {
        var mainWords = (IndexTable.WordsPerBucket << bucketBits) + 7;
        var pageWords = (IndexTable.WordsPerBucket << Math.Max(0, bucketBits - 4)) + 7;
        return RuntimeLayout.ArrayBytes(typeof(long), mainWords) + RuntimeLayout.ArrayBytes(typeof(OverflowPage), 1) + RuntimeLayout.ArrayBytes(typeof(long), pageWords);
    }

    // One native grant: its bytes and its segment object. Its metadata arrays are among the arrays.
    public static long GrantBytes(int segmentBytes) => segmentBytes + RuntimeLayout.ObjectBytes(typeof(ArenaSegment));

    // The metadata arrays of one segment of the given size: the regions and the three bitmaps of
    // their slots.
    public static long SegmentMetadataBytes(int segmentBytes)
    {
        var regions = segmentBytes / ArenaSegment.RegionSize;
        return RuntimeLayout.ArrayBytes(typeof(ArenaRegion), regions) + 3 * RuntimeLayout.ArrayBytes(typeof(ulong), regions * ArenaSegment.SlotWordsPerRegion);
    }

    // A master alone holds a directory of advisory lock segments. Size the reference
    // array independently of the budget and add the measured cost of the empty segments.
    public static long MeasuredHeadroomParts(LatticeSchema schema)
    {
        var count = MasterLocks.SegmentCount;
        return CommonParts(schema) + RuntimeLayout.ArrayBytes(typeof(LockSegment), count) + count * Headroom.LockSegmentBytes;
    }

    private static long CommonParts(LatticeSchema schema)
    {
        var types = schema.EntityTypes.Count;
        var indexes = types + schema.EntityTypes.Sum(entityType => entityType.Indexes.Count);

        return Headroom.InstanceBytes + (types * Headroom.EntityTypeBytes) + (indexes * Headroom.IndexBytes);
    }

    // The headroom of a node that does not listen, beside the array of the slots of the protection of reads:
    // its measured parts, and for a master the part for one delete (DeleteReserve), for a child ChildBytes,
    // since a child admits no write. A child holds beside them the reserve for one delete it forwards
    // (Headroom.ChildDeleteReserveBytes), which a test names on its own.
    public static long HeadroomParts(LatticeSchema schema, LatticeRoleEnum role) =>
        role == LatticeRoleEnum.Child
            ? CommonParts(schema) + Headroom.ChildBytes
            : MeasuredHeadroomParts(schema) + DeleteReserve.Part(schema);

    // The native bytes the allocator granted, the reserve included.
    public static long NativeBytes(HeldMemory held) => (long)held.GrantedSegments * held.SegmentBytes;

    public static long Native(HeldMemory held) => held.GrantedSegments * GrantBytes(held.SegmentBytes);

    public static long Arrays(HeldMemory held) => held.Arrays.Sum(ArrayBytes);

    public static long Inventory(HeldMemory held) => Native(held) + Arrays(held);

    // The store of the arrays released after the reads, as the retirement reports it: its one array, none when
    // it holds nothing, and its bytes. It is let go with its charge when it empties, so a charge before and
    // after a drain is compared beside it.
    public static IEnumerable<HeldArray> Store(HeldMemory held) =>
        held.Arrays.Where(array => array.Owner == "RetiredMemory" && array.ElementType == typeof(ReplacedArray));

    public static long StoreBytes(HeldMemory held) => Store(held).Sum(ArrayBytes);

    // The arrays of one inspection that an earlier one did not have, counted with their repetitions.
    public static List<HeldArray> Added(IReadOnlyList<HeldArray> arrays, IReadOnlyList<HeldArray> earlier)
    {
        var remaining = earlier.GroupBy(array => array).ToDictionary(group => group.Key, group => group.Count());
        var added = new List<HeldArray>();
        foreach (var array in arrays)
        {
            if (remaining.TryGetValue(array, out var count) && count > 0)
            {
                remaining[array] = count - 1;
            }
            else
            {
                added.Add(array);
            }
        }

        return added;
    }

    // Holds a charged array so that between room and room + 7 bytes are left under the limit; the
    // bytes of an array are a multiple of 8.
    public static IDisposable LeaveAbout(EngineDatabase node, long room, out long left)
    {
        var limit = node.Counters.MemoryLimit;
        var array = (limit - node.InspectHeld().Charged - room) / 8 * 8;
        var held = node.HoldBudgetBacking(checked((int)(array - RuntimeLayout.ArrayHeaderBytes)));
        left = limit - node.InspectHeld().Charged;
        Assert.InRange(left, room, room + 7);
        return held;
    }

    // Every owner is a known structure, and the structures the caller names report arrays.
    public static void ExpectOwners(HeldMemory held, params string[] exercised)
    {
        var owners = held.Arrays.Select(array => array.Owner).Distinct().Order().ToArray();
        Assert.All(owners, owner => Assert.Contains(owner, Structures));
        Assert.All(exercised, structure => Assert.Contains(structure, owners));
    }

    // The starts of the descriptors of a root that the import of a connection uses when it checks the root; the
    // starts of the import of the write executor are the master's, reported as WriteExecutor.
    public static bool StartsOfTheImport(HeldArray array) => array.Owner == "BlockImport" && array.ElementType == typeof(long);

    // The pages of deleted IDs the instance holds.
    public static int UnsavedPages(EngineDatabase node) =>
        node.InspectHeld().Arrays.Count(array => array.Owner == nameof(UnsavedChanges) && array.ElementType == typeof(long));

    // The estimate of an addition of the entity to a batch: its encoded root and PerMemberBytes.
    public static long MemberEstimate<TEntity>(EngineDatabase node, TEntity entity)
        where TEntity : class
    {
        var binding = EntityBinding<TEntity>.For(node.Schema);
        return Encoded(node, binding.EntityType, binding.ValuesForWrite(entity)) + BatchInputCharge.PerMemberBytes;
    }

    public static long MemberEstimate(EngineDatabase node, LatticeRecord record) =>
        Encoded(node, record.EntityType, record.ValuesForWrite()) + BatchInputCharge.PerMemberBytes;

    // The estimate of an update: the encoded length of its commands and PerMemberBytes.
    public static long UpdateEstimate(EngineDatabase node, LatticeUpdate update) =>
        UpdateCommands.Length(RootLayout.Compile(update.EntityType, node.Schema).Structure, update.ValidateContent().Commands) +
        BatchInputCharge.PerMemberBytes;

    // The estimate of a write unit of the members beside their lengths: the base of a unit and PerMemberBytes
    // for each member (BatchInputCharge). An ordinary write, a child transaction and a forwarded request
    // reserve it.
    public static long UnitEstimate(int members) => BatchInputCharge.PerUnitBytes + (members * BatchInputCharge.PerMemberBytes);

    // Whether the charge is exactly the inventory and the headroom, as at a point of rest.
    public static bool IsAtRest(HeldMemory held) => Inventory(held) + held.Headroom == held.Charged;

    // Before ExpectAtRest on a master whose peer is made by the test: such a peer can have its reply before the master
    // releases the request, and is no database Settled could ask. Between databases use Settled, which knows what is under
    // way; this sees only the charge, and one that never comes back fails here at the bound.
    public static async Task ComesToRestAsync(EngineDatabase node)
    {
        var held = node.InspectHeld();
        await Eventually.HoldsAsync(() => IsAtRest(held = node.InspectHeld()),
            () => $"The node did not come to rest: its charge is {held.Charged} bytes, its inventory with the headroom {Inventory(held) + held.Headroom}.");
    }

    // At a point of rest: the native grants are the allocator's, every owner is a known structure,
    // and the charge is exactly the inventory and the headroom.
    public static HeldMemory ExpectAtRest(EngineDatabase node, CountingNativeAllocator allocator)
    {
        var held = node.InspectHeld();
        ExpectOwners(held);
        Assert.Equal(allocator.OutstandingBytes, (long)held.GrantedSegments * held.SegmentBytes);
        Assert.Equal(Inventory(held) + held.Headroom, held.Charged);
        Assert.InRange(held.Peak, held.Charged, node.Counters.MemoryLimit);
        return held;
    }

    // While builders or writes are alive whose estimates the caller gives: never below the
    // inventory, and above it by at most the headroom and those estimates.
    public static HeldMemory ExpectInFlight(EngineDatabase node, CountingNativeAllocator allocator, long estimates)
    {
        var held = node.InspectHeld();
        ExpectOwners(held);
        Assert.Equal(allocator.OutstandingBytes, (long)held.GrantedSegments * held.SegmentBytes);
        var reserved = Inventory(held) + held.Headroom;
        Assert.InRange(held.Charged, reserved, reserved + estimates);
        Assert.InRange(held.Peak, held.Charged, node.Counters.MemoryLimit);
        return held;
    }

    private static long Encoded(EngineDatabase node, Schema.LatticeEntityType type, object?[] values) =>
        RootValues.Export(RootLayout.Compile(type, node.Schema), type, values).Length;
}
