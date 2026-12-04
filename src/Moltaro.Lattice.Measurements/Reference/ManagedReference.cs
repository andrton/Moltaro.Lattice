using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Reference;

// The optimized managed reference of the memory gate (docs/design/performance-requirements.md, "Accepted
// retained data memory target"): a reasonably optimized managed .NET representation of the reference
// fixture with the same records, keys, text, collections and declared indexes, compared with the same
// comparers, against which the retained footprint of the engine is measured.
//
// - Rows: an array of row structs per entity type, presized to the fixture's counts, with a free list of
//   the rows that deletes left.
// - Text: in the variant given; the values of a Dictionary field, and the Plain values that repeat, such
//   as the 16 option pairs of a setting, are shared as one instance each.
// - Collections: arrays of exactly their length; a Set keeps its members distinct; a List of references
//   holds the keys it references in their key type.
// - Indexes: a hash map of Arc.Collections (UnorderedMapSlim) for every primary key, an ordered map of
//   Arc.Collections for every declared index, OrderedMap for a unique one and OrderedMultiMap for the
//   others; text compares ordinally, a compound key by its parts in order.
// It applies the calls of the write trace and the changes of the churn trace and keeps its indexes current.
internal sealed class ManagedReference : IFixtureSide
{
    private ManagedReference() => throw new NotSupportedException("The managed reference is not built yet.");

    public string Name => throw new NotSupportedException("The managed reference is not built yet.");

    // A reference of the text variant given, loaded with the records given for a schema of the full form
    // of the fixture. The name of the side is the name of its variant.
    public static ManagedReference Load(TextVariantEnum variant, LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The managed reference is not built yet.");

    public ReadAnswer Read(ReadRequest request) =>
        throw new NotSupportedException("The managed reference is not built yet.");

    public ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The managed reference is not built yet.");

    public IEnumerable<LatticeRecord> Records() =>
        throw new NotSupportedException("The managed reference is not built yet.");

    // The instance the root of the type and key holds for the text given in the field given: the field's
    // own value, or the member of a Set, or the key or the value of a Map, whose text it is. It is a string
    // in the String variant and a byte array in the Utf8 variant, so that a caller can tell whether two
    // rows share one instance. Refused with ArgumentException when the root does not hold the text there.
    public object StoredText(string entityType, object key, string field, string text) =>
        throw new NotSupportedException("The managed reference is not built yet.");
}
