using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine;

// The headroom of an instance: the small fixed bookkeeping that the budget does not charge object
// by object — the fixed owner objects of the structures, weak references, fixed directories, the headers
// of each entity type and each index (docs/design/storage-and-maintenance.md, "The memory budget").
// It is computed from the schema and the options when the parts of the database are made and
// reserved once: at open on a master, when the schema arrives with the load on a child. Objects
// whose number grows with what the application submits are not in it; they are charged as batch
// input or as the workspace of a structure. Nor is what a read may still hold of a structure a change
// replaced or dropped: those arrays keep their charge until the reads have left (MemoryBudget, the arrays
// released after the reads). Each part is measured on the running runtime by a test that fails when the
// constant is below what it measures.
//
// The figures beside the constants were measured on Windows x64 with .NET 10 as what the managed heap
// retains once an instance is open, beside the arrays its structures report, its segment objects and
// the array of the slots of the protection of reads, which is computed for the host: each figure is the
// median of five opens, each measured from a heap that kept still, two readings in a row equal, to a
// heap that kept still with the instance open, after an instance of the same form was opened and
// closed. The schemas are those of the headroom tests: one entity type, 32 entity types, one entity type
// with 32 secondary indexes, and IndexSchema of the tests, four entity types with five secondary indexes
// and texts. A child is measured with what its connection makes on the master and without the master's
// delivery block, which is outside admission. The parts of a type and of an index follow the child,
// which retains more for each than a master does. Each figure is the most found in any of those cases,
// the parts measured before it at their constants, and each constant is 10 to 25 % above its figure, the
// margin for a host that was not measured.
//
// The headroom of a master also holds the bytes of the reserve for one delete (DeleteReserveBytes), which no
// structure takes: they are computed from the schema, not measured, and the budget lends them only to the
// one try of a single delete that its resolution refused for memory (MemoryBudget.OpenReserve). The other
// part of that reserve is not bytes but blocks: the type also makes the arena of a master hold the blocks of
// the index nodes one delete needs (HoldDeleteNodeBlocks). A child holds a reserve of its own for the single
// delete it forwards (ChildDeleteReserveBytes).
internal static class Headroom
{
    // The common fixed part, excluding read slots and the master's lock segments. Beside its type and
    // its primary index at EntityTypeBytes and IndexBytes, a master of one entity type retains at most
    // 5,888 bytes; 7 KiB is 22 % above.
    public const long InstanceBytes = 7_168;

    // The part of each entity type. A child of 32 entity types retains 2,209 bytes more for each type with
    // its primary index than a child of one; less the IndexBytes of the primary index, 865 bytes; 1,024 is
    // 18 % above.
    public const long EntityTypeBytes = 1_024;

    // The part of each index: the primary index of each entity type and each secondary index. A child of
    // one entity type with 32 secondary indexes, each on a field of its own, retains 1,126 bytes more for
    // each index than one without, beside the two arrays of the widest entry of a secondary index, which the
    // budget charges; 1,344 is 19 % above.
    public const long IndexBytes = 1_344;

    // A child's connection includes the master's queue of replies with operation IDs.
    // Measured with IndexSchema, 16,416 bytes beyond the parts above. 19 KiB allows 18 %.
    public const long ChildBytes = 19_456;

    // The fixed part a listener for children adds: a master that listens retains at most 3,072 bytes more
    // than one that does not, with IndexSchema; 3,584 is 17 % above.
    public const long ListenerBytes = 3_584;

    // A master's empty advisory lock segment, including its gate and dictionary,
    // allocates 152 bytes on Windows x64 with .NET 10. Allow 21 % above that.
    public const long LockSegmentBytes = 184;

    // The array of the slots of the protection of reads, with as many slots as ReadEpochs makes on the
    // host, which grow with its processors, so it is computed rather than measured: 16,408 bytes for 128
    // slots.
    public static long ReadSlotArrayBytes() => MemoryBudget.ArrayBytes<EpochSlot>(ReadEpochs.HostSlotCount());

    // The bytes of the reserve for one delete, which only a master holds, since a child admits no write
    // (docs/design/write-path.md, "The refusal"): what a single delete can charge the budget. Its estimate,
    // that of every write (BatchInputCharge.WriteBytes); and the growth of the queue of what is retired, whose
    // ring is empty after the drain of the resolution, at its largest (RetiredQueue.MostGrowthBytes). A delete
    // uses P places there, P = 1 + NodePool.PlacesOfOneRemove(NodePool.MostLevelsOfAnyTree) for each secondary
    // index of its entity type: its root, and in each index the places of one remove at the most levels any
    // tree reaches. P is the largest over the entity types of the schema. Nothing else of a delete is
    // charged: an index node is a block of a segment (HoldDeleteNodeBlocks). On the reference
    // fixture, whose User has three secondary indexes, the reserve is 32,704 bytes; for a schema without a
    // secondary index, 3,928 bytes.
    public static long DeleteReserveBytes(LatticeSchema schema)
    {
        var secondaryIndexes = 0;
        foreach (var entityType in schema.EntityTypes)
        {
            secondaryIndexes = Math.Max(secondaryIndexes, entityType.Indexes.Count);
        }

        return DeleteReserveBytes(secondaryIndexes);
    }

    // The bytes of the reserve for one delete of a child (Child.Forwarding.DeleteReserve): the estimate of a
    // write and the payload of one frame of request, which holds the request of a delete sent in one frame.
    // The child takes nothing else for a write it forwards; 69,244 bytes.
    public static long ChildDeleteReserveBytes => BatchInputCharge.WriteBytes(0) + Protocol.MaxDataPayload;

    // The reserve for the entity type with the most secondary indexes. Only the estimate of the ring
    // is bounded by the largest possible array. An actual request still has to fit.
    internal static long DeleteReserveBytes(int secondaryIndexes)
    {
        var placesOfOneIndex = NodePool.PlacesOfOneRemove(NodePool.MostLevelsOfAnyTree);
        var places = 1 + (secondaryIndexes * placesOfOneIndex);
        return BatchInputCharge.WriteBytes(0) + RetiredQueue<RetiredItem>.MostGrowthBytes(places);
    }

    // For the build of a master: the arena holds blocks of the size of the index nodes for one delete
    // (Storage.Arena.HoldNodeBlocks; docs/design/write-path.md, "The refusal"), for each size as many for each
    // index of the entity type with the most indexes of that node size as one remove takes from an index
    // (Indexes.NodePool.NodesOfOneRemove).
    public static void HoldDeleteNodeBlocks(Arena arena, EntityTables tables)
    {
        foreach (var table in tables.InSchemaOrder)
        {
            foreach (var size in table.Indexes.ToArray().GroupBy(index => index.Layout.NodeBytes))
            {
                arena.HoldNodeBlocks(size.First().Layout.PayloadBytes, NodePool.NodesOfOneRemove * size.Count());
            }
        }
    }

    // What a child holds as long as it is open, whichever load it has: ChildBytes and the reserve for one delete. The rest
    // belongs to its load (OfLoad).
    public static long OfChild => ChildBytes + ChildDeleteReserveBytes;

    // What the data of an instance needs: InstanceBytes and ReadSlotArrayBytes, plus EntityTypeBytes for each entity type,
    // plus IndexBytes for each entity type and each secondary index.
    public static long OfLoad(LatticeSchema schema)
    {
        var types = schema.EntityTypes.Count;
        var indexes = types;
        foreach (var entityType in schema.EntityTypes)
        {
            indexes += entityType.Indexes.Count;
        }

        return InstanceBytes + ReadSlotArrayBytes() + types * EntityTypeBytes + indexes * IndexBytes;
    }

    // OfLoad, and OfChild on a child. A master adds the advisory lock directory, its reserve for one delete and, when
    // listening, ListenerBytes.
    public static long For(LatticeSchema schema, LatticeDatabaseOptions options)
    {
        var headroom = OfLoad(schema);
        if (options.Role == LatticeRoleEnum.Child)
        {
            return headroom + OfChild;
        }

        headroom += MemoryBudget.ArrayBytes<LockSegment>(AdvisoryLocks.SegmentCount)
            + AdvisoryLocks.SegmentCount * LockSegmentBytes;
        headroom += DeleteReserveBytes(schema);
        if (options.ListenUri is not null)
        {
            headroom += ListenerBytes;
        }

        return headroom;
    }
}
