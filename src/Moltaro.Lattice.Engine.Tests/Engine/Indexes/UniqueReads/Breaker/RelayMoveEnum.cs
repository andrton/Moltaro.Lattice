namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// What the writer of a relay does with the slots the readers read.
internal enum RelayMoveEnum
{
    // One batch of two replacements: the owner goes back to its waiting slot and another relay takes the slot.
    PassByReplacements = 1,

    // One batch in which the owner is deleted, or the next one inserted, or both.
    PassByDeleteAndInsert = 2,

    // The owners of two slots change places.
    Swap = 3,

    // The owners of three slots go round.
    Rotate = 4,

    // The owner leaves in one write and the next relay takes the slot in the write after it: nobody has it at one position.
    LeaveFreeForOnePosition = 5,

    // The owner is written again, its label perhaps in the other case.
    Rewrite = 6,

    // A write of an entity type without an index.
    Unrelated = 7,

    // A relay beside the slot comes or goes, so that leaves split about it.
    Crowd = 8,

    // The relay that stands before the slot goes to a slot beside its own, or back: a write into the leaf before the separator.
    ShiftNeighbour = 9,
}
