namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// What an insert did to the leaf it went into (SplitWatch).
internal enum SplitKindEnum
{
    // The leaf fitted the entry and was copied with it.
    None,

    // An entry after the end of the full last leaf started a leaf of its own.
    Appended,

    // The leaf split in the middle of its bytes.
    Middle,

    // A split at the insert point whose first part holds the entries before the insert point and the new
    // entry.
    FormA,

    // A split at the insert point whose first part holds the entries before the insert point alone, and
    // whose second part begins with the new entry, more entries after it.
    FormB,

    // A split at the insert point at the end of a leaf that is not the last: the leaf rewritten whole and
    // the new entry alone in a leaf of its own.
    AtTheEnd,
}
