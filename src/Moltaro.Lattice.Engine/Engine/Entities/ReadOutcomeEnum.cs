namespace Moltaro.Lattice.Engine.Entities;

// What a read of one entity found (EntityTable).
internal enum ReadOutcomeEnum
{
    NotFound = 0,

    Found = 1,

    // Nothing was read: the child has let go of the load of this table, or is about to. The table of the next load has the
    // answer (Sets.SetOperations).
    LoadEnded = 2,
}
