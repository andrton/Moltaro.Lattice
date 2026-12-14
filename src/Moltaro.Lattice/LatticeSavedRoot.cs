using System.Buffers;

namespace Moltaro.Lattice;

/// <summary>One root that a checkpoint saves into the base of a store.</summary>
/// <param name="TypeId">The entity type of the root.</param>
/// <param name="Key">
/// The canonical bytes of the primary key, of any length. Two roots of one entity type
/// hold equal keys exactly when these bytes are equal, whatever spelling each stores.
/// </param>
/// <param name="RootId">The stored root ID of this lifetime of the key, which a later removal names.</param>
/// <param name="Image">Opaque engine bytes, possibly segmented, borrowed until the call completes.</param>
public readonly record struct LatticeSavedRoot(
    int TypeId, ReadOnlyMemory<byte> Key, long RootId, ReadOnlySequence<byte> Image);
