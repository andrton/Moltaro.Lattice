using System.Diagnostics.CodeAnalysis;

namespace Moltaro.Lattice.Schema;

/// <summary>
/// An entity type declared in the schema: its name, fields, primary key and secondary
/// indexes, and optionally the .NET class that represents its entities.
/// </summary>
/// <remarks>
/// Two rules of the schema language bound what one entity stores, the same in every process,
/// and a database checks them when it opens. What an entity stores at a fixed width, which is
/// every scalar field at its width, the fields of its owned values at every depth, 16 bytes for
/// each String, Binary and List among them, a null bitmap of one bit for each value that can be
/// null and a header of 32 bytes, fits one block of 65,536 bytes. What one element of a List
/// stores in the same way fits one chunk of 65,504 bytes, an element that holds a String, a
/// Binary or a List with room for 64 bytes of each. A database whose schema breaks one does not
/// open: the open fails with <see cref="LatticeErrorEnum.InvalidSchema"/>, with the entity type
/// named. A Reference uses the target's key widths, one 16-byte descriptor per String
/// even for dictionary text, and one null bit for the whole reference if optional.
/// A collection record reserves 64 bytes per descriptor including those of a Reference.
/// </remarks>
public sealed class LatticeEntityType
{
    private readonly Dictionary<string, LatticeField> _fieldsByName;
    private readonly Dictionary<string, LatticeIndex> _indexesByName;

    // The fields, which the schema alone holds: Fields shows them read-only, so that no caller
    // changes a compiled schema through a cast (LatticeSchema), and the paths of a read and a write
    // take them as a span (FieldsByOrdinal).
    private readonly LatticeField[] _fields;

    internal LatticeEntityType(int id, string name, string? clrTypeName, LatticeField[] fields, ReferenceTarget target, LatticeIndex[] indexes, LatticeField? version, LatticeStringEncodingEnum stringEncoding, LatticeFingerprint layoutFingerprint)
    {
        Id = id;
        Name = name;
        ClrTypeName = clrTypeName;
        _fields = fields;
        HoldsCompositeReferences = fields.Any(field => field.Declaration.HoldsCompositeReferences);
        Fields = new ReadOnlyArray<LatticeField>(fields);
        Target = target;
        PrimaryKey = target.PrimaryKey;
        Indexes = new ReadOnlyArray<LatticeIndex>(indexes);
        Version = version;
        StringEncoding = stringEncoding;
        LayoutFingerprint = layoutFingerprint;
        _fieldsByName = fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        _indexesByName = indexes.ToDictionary(index => index.Name, StringComparer.Ordinal);
    }

    /// <summary>The stable identity of the entity type within the schema.</summary>
    public int Id { get; }

    /// <summary>The entity type name. Every entity type is accessible by it.</summary>
    public string Name { get; }

    /// <summary>
    /// The full name of the .NET class that represents entities of this type, such as
    /// <c>MyApp.Directory.User</c>. Optional: <see langword="null"/> when the entity type is
    /// accessed only by name, through records. A .NET class is named by at most one type of
    /// the schema, see <see cref="LatticeOwnedType.ClrTypeName"/>.
    /// </summary>
    public string? ClrTypeName { get; }

    /// <summary>All fields in declaration order.</summary>
    public IReadOnlyList<LatticeField> Fields { get; }

    // The fields in declaration order, which is the order of their ordinals (LatticeField.Ordinal), for
    // the paths of a read and a write: a span over the array Fields shows, indexed without a call
    // through an interface and enumerated without an enumerator.
    internal ReadOnlySpan<LatticeField> FieldsByOrdinal => _fields;

    internal bool HoldsCompositeReferences { get; }

    /// <summary>
    /// The required, immutable fields that identify an entity, in the order of the field IDs
    /// in the descriptor's <c>PrimaryKey</c> array. Each distinct top-level field appears at
    /// most once and must be an integer, a String or a Guid. Supply the scalar for one field
    /// and a <see cref="Lattice.PrimaryKey"/> for two or more.
    /// </summary>
    public IReadOnlyList<LatticeField> PrimaryKey { get; }

    // Update paths use the schema's field instances. Indexing avoids the
    // 32-byte enumerator measured per Contains call on .NET 10 x64 Release.
    internal bool IsPrimaryKeyField(LatticeField field)
    {
        var key = PrimaryKey;
        for (var index = 0; index < key.Count; index++)
        {
            if (ReferenceEquals(key[index], field))
            {
                return true;
            }
        }

        return false;
    }

    // An identity and a reference to it have the same declarations and equality.
    internal ReferenceTarget Target { get; }

    /// <summary>The declared secondary indexes, in declaration order.</summary>
    public IReadOnlyList<LatticeIndex> Indexes { get; }

    /// <summary>
    /// The field the schema names as the version of this entity type, or <see langword="null"/>
    /// when it names none. The database owns its value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The version is declared in the JSON schema as <c>"Version": "ConcurrencyStamp"</c>: one
    /// top-level field of type <c>Int64</c> or <c>String</c>, not a key field, in no index and not
    /// inside an owned value. Every read fills it with the revision of the state it read, in a
    /// class, a <see cref="Access.LatticeRecord"/> and a view alike, and a successful insert,
    /// replace or upsert writes the new version into the object that was passed. An insert and an
    /// upsert ignore the value they are given, and a partial update may not assign it.
    /// </para>
    /// <para>
    /// A replace, and a delete given the entity, succeed only when the version is the current one:
    /// a stale version, a missing entity, an unset version (0, <see langword="null"/> or empty)
    /// and any value the database did not assign fail with
    /// <see cref="LatticeErrorEnum.RevisionConflict"/> and change nothing. A delete by key and an
    /// upsert check no version.
    /// </para>
    /// <para>
    /// A <c>String</c> version holds the text of <see cref="LatticeRevision.ToString"/>, the whole
    /// revision, which <see cref="LatticeRevision.Parse"/> reads back. An <c>Int64</c> version holds
    /// 64 of the 128 bits of the revision. Its bounds, while the history has fewer than 2^48
    /// positions:
    /// </para>
    /// <list type="bullet">
    /// <item>No state has the value 0.</item>
    /// <item>Two states written by one master between its open and its close, of one entity or of
    /// two, have different values while a batch has fewer than 65,536 members. Beyond that they can
    /// be equal by chance.</item>
    /// <item>Two states with an open of the store between them have equal values only by chance,
    /// about 1 in 2^60. So does a state of another history.</item>
    /// <item>When a failover of the store lost commits, the next master uses their positions again. A
    /// value of a lost state is equal to that of the state written in its place by a chance of 1 in
    /// 2^32. A <c>String</c> version has this chance too, and no other.</item>
    /// </list>
    /// <para>
    /// A batch of any size is still accepted; only these statements narrow beyond the bounds. An
    /// <c>Int64</c> version does not convert to a revision; a partial update takes its expected
    /// revision from <c>TryGet</c>.
    /// </para>
    /// <para>
    /// A view of an entity (<see cref="Access.LatticeRecordView"/>) gives the version as any field gives its
    /// value, through <see cref="Access.LatticeValueView.Get{TValue}"/> or <see cref="Access.LatticeValueView.GetString"/>.
    /// The version is not stored, so the byte accessors of its view, <see cref="Access.LatticeValueView.ByteLength"/>,
    /// <see cref="Access.LatticeValueView.PartCount"/> and <see cref="Access.LatticeValueView.GetPart"/>, refuse it with
    /// <see cref="InvalidOperationException"/>. Generic code recognises the field by comparing it with
    /// <see cref="Version"/>.
    /// </para>
    /// <para>
    /// The declaration is part of <see cref="LatticeSchema.Fingerprint"/>, not of
    /// <see cref="LayoutFingerprint"/>: it changes no storage.
    /// </para>
    /// </remarks>
    public LatticeField? Version { get; }

    // The encoding of the schema, in which the text of an entity is stored: a write counts a String
    // value against the bound of one value in it (ValueBound).
    internal LatticeStringEncodingEnum StringEncoding { get; }

    /// <summary>
    /// The fingerprint of how one entity of this type is stored: the string encoding of the
    /// schema, which fields form the primary key, and everything the entity stores, field by
    /// field.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Of the primary key it covers the ordered IDs of the key fields. Of every field it covers
    /// the identity, type, nullability, string storage and, for an Enum field, the underlying
    /// type of its enum type. For an Owned field it covers the identity of the owned type and
    /// every field of it in the same way as a field of the entity type, and so on through the
    /// owned values inside it, which ends because an owned type does not contain itself, see
    /// <see cref="LatticeOwnedType"/>. For a List, a Map or a Set it covers the declarations
    /// of the element, the key and the value in the same way: type, nullability, string
    /// storage and the underlying type of an enum; an element, a key or a value that is itself
    /// an owned value, a reference or a collection is covered as a field of that type is. For a
    /// Reference it covers the ordered storage types of the target's key fields and nothing
    /// else of that entity type. So it changes when a field is added to an owned type that the
    /// entity type uses, when the declaration of an element changes, when the key type of a
    /// referenced entity type changes, and when the key fields or their order change.
    /// </para>
    /// <para>
    /// It does not change when a comparison, an index, a name, the version or the .NET class changes, or
    /// when another entity type changes in a way that does not alter what this one stores.
    /// The identity of the entity type is not part of it either: layout fingerprints are
    /// compared for one entity type in two versions of a schema, and two entity types with
    /// the same fields and the same ordered key fields have the same layout fingerprint. Entities of
    /// two schemas whose entity type has the same layout fingerprint are stored alike; when it
    /// differs, the entities of that type have to be converted.
    /// <see cref="LatticeSchema.Fingerprint"/> covers more.
    /// </para>
    /// </remarks>
    public LatticeFingerprint LayoutFingerprint { get; }

    /// <summary>Finds a field by name.</summary>
    /// <param name="name">The field name.</param>
    /// <param name="field">The field, when found.</param>
    /// <returns><see langword="true"/> when the entity type has the field.</returns>
    public bool TryGetField(string name, [NotNullWhen(true)] out LatticeField? field) =>
        _fieldsByName.TryGetValue(name, out field);

    /// <summary>Returns one field directly on this entity type.</summary>
    /// <param name="name">One field name, compared ordinally and case-sensitively.</param>
    /// <exception cref="ArgumentException">The name contains a dot or is absent from this entity type.</exception>
    /// <exception cref="ArgumentNullException">The name is null.</exception>
    public LatticeField GetField(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        return TryGetField(name, out var field)
            ? field
            : throw new ArgumentException($"Entity type '{Name}' has no field '{name}'.", nameof(name));
    }

    /// <summary>Finds a declared secondary index by name.</summary>
    /// <param name="name">The index name.</param>
    /// <param name="index">The index, when found.</param>
    /// <returns><see langword="true"/> when the entity type declares the index.</returns>
    public bool TryGetIndex(string name, [NotNullWhen(true)] out LatticeIndex? index) =>
        _indexesByName.TryGetValue(name, out index);

    /// <summary>Returns the entity type name.</summary>
    public override string ToString() => Name;
}
