using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Writes;

// One operation of a write batch as the write path executes it (WriteCoordinator.SubmitBatchAsync, and
// WriteCoordinator.Forward for a batch a child forwarded) and as a child forwards it
// (Child.Forwarding.Forwarder.WriteBatchAsync): what it does, to which entity, under which condition, and for an
// insert, a replace or an upsert the root of the entity in the load format, after its envelope, which the write
// path places when it prepares the batch (WriteExecutor). A partial update brings its commands
// instead. The members of a batch are in the order they were added.
internal readonly record struct BatchMember(
    WriteKindEnum Kind,
    EntityTable Table,
    EntityKey Key,
    ExpectedState? Expected,
    ReadOnlySequence<byte> Root,
    UpdateInput? Update = null,
    byte[]? InputWidths = null)
{
    // The place among the members of a batch of the member whose number is given (RevisionParts.MemberNumber),
    // which a refusal reports as LatticeException.OperationIndex.
    public static int PlaceOf(uint number) => number == 0 ? 0 : (int)number - 1;
}
