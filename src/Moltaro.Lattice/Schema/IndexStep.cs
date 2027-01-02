namespace Moltaro.Lattice.Schema;

// One step of the path of an index part, as a descriptor, a saved schema and a fingerprint write it: a
// field by its identity, or a word after the field of a collection, whose identity is then 0.
internal readonly record struct IndexStep(int FieldId, CollectionMemberEnum Member)
{
    public static IndexStep OfField(int fieldId) => new(fieldId, CollectionMemberEnum.None);

    public static IndexStep OfMember(CollectionMemberEnum member) => new(0, member);

    public bool IsField => Member == CollectionMemberEnum.None;
}
