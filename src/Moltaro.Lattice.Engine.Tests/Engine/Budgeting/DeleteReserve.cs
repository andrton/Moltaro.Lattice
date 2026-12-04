using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

// The reserve a master keeps so that a single delete, one entity in one call, is never refused for memory
// (docs/decisions/write-admission.md, "Master writes under memory pressure"). It has two parts: bytes in the
// headroom, and blocks of the size of the nodes of the indexes held in the arena, two for each index of the
// entity type with the most indexes of that size. Only a single delete takes it, on the publishing thread, in
// one more try after the last ordinary try of the resolution of a refused write; it is whole again once that
// delete has completed and what it retired is freed after the reads.
//
// The bytes part covers what one delete charges beside its nodes: the estimate of a write unit of one member,
// and the growth of the queue of what is retired (RetiredQueue) to the places the delete holds, one for its
// root and, for each secondary index, one for each level of the tree and one more. The queue grows by
// doubling, and while it grows the old ring and the new one are charged together, so with P the places of
// the entity type that needs the most, the queue takes at most a ring of 2P - 2 places beside one of P - 1;
// an empty queue grows to 4 places at the least, at once.
// The levels of a tree are bounded by its history, since inner nodes are never merged: an inner node splits
// only after c + 1 separators have arrived, c >= 1 the inner credit of its index, and fewer than 2^64 entries
// are ever inserted into one index, so a tree has at most 2 + 64 / log2(c + 1) levels, 66 in every index.
internal static class DeleteReserve
{
    // The one reason of the tests that need the reserve.
    public const string NotImplemented = "The reserve for one delete is not implemented yet.";

    // The most levels of the tree of any index.
    public const int Levels = 66;

    // The places in the queue of what is retired that a delete of the entity type with the most holds.
    public static int Places(LatticeSchema schema) =>
        schema.EntityTypes.Max(entityType => 1 + (entityType.Indexes.Count * (Levels + 1)));

    // The bytes part of the reserve of a master of the schema.
    public static long Part(LatticeSchema schema)
    {
        var places = Places(schema);
        var grown = RuntimeLayout.ArrayBytes(typeof(RetiredItem), Math.Max(4, (2 * places) - 2));
        var replaced = places > 4 ? RuntimeLayout.ArrayBytes(typeof(RetiredItem), places - 1) : 0;

        return HeldInventory.UnitEstimate(1) + grown + replaced;
    }
}
