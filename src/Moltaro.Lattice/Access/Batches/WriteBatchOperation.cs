using System.Buffers;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Batches;

// One operation of a write batch, as it was captured when it was added: what it does, to which entity,
// under which condition, and the root of the entity the engine encoded then (IWriteBatchExecutor). Root is
// empty for a deletion. InputWidths holds the supplied key widths for deletes
// and updates, or the widths of references inside a full root. WriteBack, for an insert, a replace or an
// upsert of an entity type with a version, leaves the version of the state it made in the object or the
// record it was given, once the batch has committed.
internal readonly record struct WriteBatchOperation(
    WriteKindEnum Kind,
    LatticeEntityType EntityType,
    object Key,
    ExpectedState? Expected,
    ReadOnlySequence<byte> Root,
    UpdateInput? Update = null,
    byte[]? InputWidths = null,
    Action<RevisionParts>? WriteBack = null);
