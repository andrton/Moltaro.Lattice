using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Reference;

// The optimized managed reference of the memory gate (docs/design/performance-requirements.md, "Accepted
// retained data memory target"): a reasonably optimized managed .NET representation of the reference
// fixture with the same records, keys, text, collections and declared indexes, compared with the same
// comparers, against which the retained footprint of the engine is measured.
//
// Description says what it holds and how, and the report of the gate prints it beside the figures.
//
// The primary map of each table is the smaller of the two hash maps presized to the fixture's count of
// the table, fixed here from their layout before any run. Both hold a slot of a 4-byte bucket and a
// 24-byte entry for a key of 8 bytes; Dictionary rounds the capacity up to a prime, UnorderedMapSlim of
// Arc.Collections to a power of two. For 100,000 users that is 108,631 slots against 131,072, for 10,000
// groups or settings 10,103 against 16,384, and for 1,000 roles 1,103 against 1,024: a Dictionary for
// User, Group and Setting, an UnorderedMapSlim for Role.
// It applies the calls of the write trace and the changes of the churn trace and keeps its indexes current.
// It is used by one thread at a time: it is measured, and its reads are compared, never timed.
internal abstract class ManagedReference : IFixtureSide
{
    // What the reference holds and how, as the report of the gate describes it.
    public static IReadOnlyList<string> Description =>
    [
        "Rows: an array of row structs per entity type, presized to the fixture's counts, with a free list of the rows that deletes left.",
        "Text: in the variant of the side; the values of a Dictionary field, and the Plain values that repeat, such as the 16 option pairs of a setting, are shared as one instance each.",
        "Collections: arrays of exactly their length; a Set keeps its members distinct; a List of references holds the keys it references in their key type.",
        "Primary keys: per table the smaller of a presized Dictionary and an UnorderedMapSlim of Arc.Collections at the fixture's count, by the layout count of both: a Dictionary for User, Group and Setting, an UnorderedMapSlim for Role; the slots beyond the entries are unused capacity.",
        "Declared indexes: B+trees of Kaos.Collections, a RankedDictionary from the key to the row for a unique index (User ByLogin, Role ByName) and a RankedMap from the key to the row for the others, which returns equal keys in the order they were added; a B+tree has no presizing, its nodes are made as entries arrive. Text compares ordinally, a compound key by its parts in order.",
        "The pool of shared text: a HashSet presized to its 128 values, whose key is the stored instance, found by its content.",
        "It keeps no revision per entity, which the engine keeps: that makes it 8 to 16 bytes a row leaner, an omission that favors the reference and so leaves the comparison conservative.",
    ];

    public abstract string Name { get; }

    // A reference of the text variant given, loaded with the records given for a schema of the full form
    // of the fixture. The name of the side is the name of its variant.
    public static ManagedReference Load(TextVariantEnum variant, LatticeSchema schema, IEnumerable<LatticeRecord> fixture)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fixture);

        ManagedReference reference = variant switch
        {
            TextVariantEnum.String => new ManagedReference<string, StringForm>(variant, schema),
            TextVariantEnum.Utf8 => new ManagedReference<byte[], Utf8Form>(variant, schema),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "There is no such variant of the reference."),
        };

        reference.Load(fixture);

        return reference;
    }

    public abstract ReadAnswer Read(ReadRequest request);

    public abstract ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken);

    public abstract IEnumerable<LatticeRecord> Records();

    // The instance the root of the type and key holds for the text given in the field given: the field's
    // own value, or the member of a Set, or the key or the value of a Map, whose text it is. It is a string
    // in the String variant and a byte array in the Utf8 variant, so that a caller can tell whether two
    // rows share one instance. Refused with ArgumentException when the root does not hold the text there.
    public abstract object StoredText(string entityType, object key, string field, string text);

    // The layout count of everything the reference holds, by component (ReferenceLayout).
    public abstract Dictionary<FootprintComponentEnum, long> Attribute();

    protected abstract void Load(IEnumerable<LatticeRecord> fixture);
}
