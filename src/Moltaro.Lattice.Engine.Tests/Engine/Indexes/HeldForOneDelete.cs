namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// The blocks a master holds for the index nodes of one delete (EngineDatabase.HeldNodeBlocks), which take
// slots of the size of the nodes beside the trees, the pools and the other blocks of that size, from the first
// index node of their size on, and which a child does not hold. A test that counts the slots of that size
// counts them through this.
internal static class HeldForOneDelete
{
    // How many blocks of the size given the database holds for one delete.
    public static int Blocks(EngineDatabase database, int blockSize) =>
        database.HeldNodeBlocks().Where(held => held.BlockSize == blockSize).Sum(held => held.Held);
}
