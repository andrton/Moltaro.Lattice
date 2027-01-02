using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// The collection an index goes through: where a root stores it, and how the entries lie in it.
internal sealed class MemberPlace(StoredField collection, StructureLayout entry)
{
    public readonly StoredField Collection = collection;

    public StructureLayout Entry => entry;
}
