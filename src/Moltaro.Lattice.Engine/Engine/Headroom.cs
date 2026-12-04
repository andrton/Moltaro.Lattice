using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Schema;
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
internal static class Headroom
{
    // The fixed part of every instance beside the slots of the protection of reads. Beside its type and
    // its primary index at EntityTypeBytes and IndexBytes, a master of one entity type retains at most
    // 5,888 bytes; 7 KiB is 22 % above.
    public const long InstanceBytes = 7_168;

    // The part of each entity type. A child of 32 entity types retains 2,209 bytes more for each type with
    // its primary index than a child of one; less the IndexBytes of the primary index, 865 bytes; 1,024 is
    // 18 % above.
    public const long EntityTypeBytes = 1_024;

    // The part of each index: the primary index of each entity type and each secondary index. A child of
    // one entity type with 32 secondary indexes, each on a field of its own, retains 1,170 bytes more for
    // each index than one without; 1,344 is 15 % above.
    public const long IndexBytes = 1_344;

    // The fixed part a child adds. Beside the parts above at their constants a child retains at most 12,520
    // bytes, with IndexSchema; 15 KiB is 23 % above.
    public const long ChildBytes = 15_360;

    // The fixed part a listener for children adds: a master that listens retains at most 3,072 bytes more
    // than one that does not, with IndexSchema; 3,584 is 17 % above.
    public const long ListenerBytes = 3_584;

    // The array of the slots of the protection of reads, with as many slots as ReadEpochs makes on the
    // host, which grow with its processors, so it is computed rather than measured: 16,408 bytes for 128
    // slots.
    public static long ReadSlotArrayBytes() => MemoryBudget.ArrayBytes<EpochSlot>(ReadEpochs.HostSlotCount());

    // InstanceBytes and ReadSlotArrayBytes, plus EntityTypeBytes for each entity type, plus IndexBytes for
    // each entity type and each secondary index, plus ChildBytes or ListenerBytes when the options open one.
    public static long For(LatticeSchema schema, LatticeDatabaseOptions options)
    {
        var types = schema.EntityTypes.Count;
        var indexes = types;
        foreach (var entityType in schema.EntityTypes)
        {
            indexes += entityType.Indexes.Count;
        }

        var headroom = InstanceBytes + ReadSlotArrayBytes() + types * EntityTypeBytes + indexes * IndexBytes;
        if (options.Role == LatticeRoleEnum.Child)
        {
            headroom += ChildBytes;
        }
        else if (options.ListenUri is not null)
        {
            headroom += ListenerBytes;
        }

        return headroom;
    }
}
