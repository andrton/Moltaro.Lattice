namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// When a look that met no owner over two leaves, while the position moved, says that nobody has the value (CopiedLook).
internal enum LookRuleEnum
{
    // The rule of the engine: the first leaf is the same node when it is read again, and so are the roots behind its entries.
    AsTheEngine = 1,

    // Always: only the stamps of the roots met ask for another look.
    StampsAlone = 2,

    // The first leaf is the same node. A coming owner whose entry stands in it already is not seen.
    LeafAlone = 3,

    // The roots behind the entries of whatever leaf stands there now. An owner that came into the first leaf and went on is not
    // seen.
    RootsAlone = 4,
}
