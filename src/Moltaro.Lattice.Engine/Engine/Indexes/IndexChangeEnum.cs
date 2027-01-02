namespace Moltaro.Lattice.Engine.Indexes;

// What one write does to one index over fields: the entry the old state of the entity contributes
// against the entry its new state contributes (SecondaryIndex.ChangeOf). A state of a root contributes
// one entry to each, a null part included. A state contributes any number of entries to an index over
// the members of a collection, so what a write does to one is a MemberChange.
internal enum IndexChangeEnum
{
    // The two entries are the same bytes: the index does not change.
    None = 0,

    // An insert of the entity: the new entry is added, before the position of the write.
    Insert = 1,

    // A delete of the entity: the old entry is taken away, after the position of the write.
    Remove = 2,

    // The key changed: the new entry is added before the position and the old one taken away after it.
    Move = 3,

    // The key is equal by the order and its bytes differ, a text under another case or a Decimal of
    // another scale: the entry is replaced at its place, after the position.
    Rewrite = 4,
}
