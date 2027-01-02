namespace Moltaro.Lattice.Schema;

// What of a collection a word in the path of an index part names. The names are the words of the
// descriptor. The numbers stand in a saved schema and in a fingerprint, so they never change.
internal enum CollectionMemberEnum : byte
{
    // No word: a step that is a field, and a part that goes through no collection.
    None = 0,

    Element = 1,

    Key = 2,

    Value = 3,
}
