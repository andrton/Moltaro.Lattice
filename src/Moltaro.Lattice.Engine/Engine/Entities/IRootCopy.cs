using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Entities;

// How a read makes the owned copy of one root that it returns: an object of a class or a record (Q06:
// the read protects access while it copies). A value type, so that the read protocol of EntityTable
// is compiled for each copy and calls it without virtual dispatch.
//
// An owned read has two steps (docs/design/arena-protocol.md, "Deferred reclamation").
// Copy runs inside the epoch. It copies the root into engine memory without waiting or running
// application code. The reader is valid only during that step. The state is that of the root, whose
// version the result holds on an entity type with one (LatticeEntityType.Version).
// Build runs after the read has left the protection, and only when there is something to return:
// it makes the result from the copy, and the constructor and the set accessors of a class run there.
// Return gives back whatever Copy rented, and the read calls it in a finally, so that a constructor
// or a set accessor that throws leaves nothing rented; a second Return does nothing.
internal interface IRootCopy<out TResult>
    where TResult : class
{
    // For a search, inside the epoch, of a root it met: whether the root matches everything asked beside the key of the search.
    // True for every copy but the marked one (IHasConditions). Adds the members it looks at to what the round of the step has
    // passed (SecondaryIndex.MembersOfAnEntry).
    bool Accepts(in RootReader reader, RootHandle identity, ref int passed);

    void Copy(in RootReader reader, in RevisionParts state);

    TResult Build();

    void Return();
}
