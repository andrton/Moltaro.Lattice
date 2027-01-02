namespace Moltaro.Lattice.Schema;

/// <summary>
/// One component of an index key: a field of the entity type, a field inside an owned value of
/// it, or the members of a collection, reached through a path of fields.
/// </summary>
/// <remarks>
/// <para>
/// Every step of a path but the last is an <see cref="LatticeFieldTypeEnum.Owned"/> field or a
/// collection. The field of a collection is followed by a word, one of those that declare the
/// collection: <c>"Element"</c> for a List or a Set, <c>"Key"</c> or <c>"Value"</c> for a Map.
/// After <c>"Element"</c> and <c>"Value"</c> the path goes on through an owned value, so
/// <c>[5, "Element", 2]</c> is the field 2 of every member of the List 5. An entity is then found
/// by each of its members. A path that goes through a collection without a word, or has a word
/// that does not fit the field before it, is refused with
/// <see cref="LatticeErrorEnum.InvalidSchema"/>, with the index named.
/// </para>
/// <para>
/// A path goes through one collection at most, which may lie inside an owned value. All parts of
/// an index that go through a collection go through the same one, reached by the same path, and a
/// key compares them with one member: the <c>Lines</c> of <c>Home</c> and those of <c>Work</c>
/// are two collections. Anything else is refused with
/// <see cref="LatticeErrorEnum.InvalidSchema"/>.
/// </para>
/// <para>
/// The value a part ends at, which for a plain part is that of the field itself, is one of three: a
/// scalar that is not <see cref="LatticeFieldTypeEnum.Binary"/>, an
/// <see cref="LatticeFieldTypeEnum.Enum"/>, a <see cref="LatticeFieldTypeEnum.Reference"/>. A
/// Reference is one component ordered by its target's key fields in sequence,
/// using each field's comparison. A part
/// that ends at a Binary or an Owned value, a List, a Map or a Set is refused with
/// <see cref="LatticeErrorEnum.InvalidSchema"/>, with the index and the field named: an owned
/// value is indexed through a path to a field inside it.
/// </para>
/// <para>
/// In the descriptor an element of the <c>Fields</c> of an index is one field identity or a
/// list of steps, from the field of the entity type down to the indexed value. A list of one
/// identity is that field itself: <c>[[2]]</c> and <c>[2]</c> declare the same part, and the
/// index has the same fingerprint with either. An empty list is refused with
/// <see cref="LatticeErrorEnum.InvalidSchema"/>, with the index named.
/// </para>
/// <para>
/// When an owned value on the path is absent, the component has no value: it is
/// <see langword="null"/>, with the rules of a component without a value: a search for
/// <see langword="null"/> finds the entity, and a unique index does not compare it. An owned value
/// before a collection is different: without it there is no collection, as when the collection itself
/// is absent or empty. An entity without members is not in the index, and no key finds it.
/// </para>
/// </remarks>
public sealed class LatticeIndexPart
{
    // The member says which members of a collection the part goes through, and collectionStep where its field
    // stands in the path; None and -1 for a part that goes through no collection.
    internal LatticeIndexPart(LatticeField[] path, int collectionStep, CollectionMemberEnum member)
    {
        Path = new ReadOnlyArray<LatticeField>(path);
        Field = path[^1];
        CollectionStep = collectionStep;
        Member = member;

        var memberDeclaration = MemberOf(collectionStep < 0 ? null : path[collectionStep].Declaration, member);
        var endsAtMember = collectionStep == path.Length - 1;
        Declaration = endsAtMember ? memberDeclaration! : Field.Declaration;
        ValueName = endsAtMember ? $"{Field.Name}.{member}" : Field.Name;

        // Every step but the last is an owned value, which is absent when it is nullable and
        // has no value. What lies before the members leaves no entry when it is absent, so only the
        // member and the steps after it count.
        CanBeNull = memberDeclaration?.IsNullable == true || path.Skip(collectionStep + 1).Any(step => step.Declaration.IsNullable);
    }

    /// <summary>
    /// The fields from a field of the entity type down to the indexed value, in that order, the field
    /// of a collection on the way included; one element for a field of the entity type itself. A word
    /// of the descriptor is no field: <c>[6, "Key"]</c> and <c>[6, "Value"]</c> have one path and are
    /// two parts, which <see cref="Declaration"/> tells apart.
    /// </summary>
    public IReadOnlyList<LatticeField> Path { get; }

    /// <summary>
    /// The last field of the path: the indexed field, or the field of the collection whose elements,
    /// keys or values are indexed.
    /// </summary>
    public LatticeField Field { get; }

    /// <summary>
    /// The declaration of the indexed value, which a value of a search key has to fit: that of
    /// <see cref="Field"/>, or that of the element, the key or the value of the collection when the path
    /// ends at one. For <c>[3, "Element"]</c> it is the <see cref="LatticeValueDeclaration.Element"/> of
    /// the field 3.
    /// </summary>
    public LatticeValueDeclaration Declaration { get; }

    // Where the field of the collection stands in the path, and what of its members the part takes; -1
    // and None for a part that goes through no collection.
    internal int CollectionStep { get; }

    internal CollectionMemberEnum Member { get; }

    // How a message names the indexed value.
    internal string ValueName { get; }

    // Whether a value of this part can be null: the indexed value is nullable, or an owned
    // value on the path is; for members, only what stands from the member on.
    internal bool CanBeNull { get; }

    // The path as it is declared: each field, and the word after the field of the collection.
    internal IndexStep[] Steps()
    {
        var steps = new List<IndexStep>(Path.Count + 1);
        for (var step = 0; step < Path.Count; step++)
        {
            steps.Add(IndexStep.OfField(Path[step].Id));
            if (step == CollectionStep)
            {
                steps.Add(IndexStep.OfMember(Member));
            }
        }

        return [.. steps];
    }

    // What the word names at a position of the declaration given: null when the word does not fit it.
    internal static LatticeValueDeclaration? MemberOf(LatticeValueDeclaration? collection, CollectionMemberEnum member) => member switch
    {
        CollectionMemberEnum.Element => collection?.Element,
        CollectionMemberEnum.Key => collection?.Key,
        CollectionMemberEnum.Value => collection?.Value,
        _ => null,
    };
}
