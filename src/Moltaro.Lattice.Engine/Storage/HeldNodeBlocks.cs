namespace Moltaro.Lattice.Storage;

// The blocks the arena holds in one size class for the index nodes of one delete (Arena.HoldNodeBlocks):
// how many it holds at most, its target, and how many it holds now, prepared blocks that no reader can reach
// and no root owns, linked through their own payload, the address of the next one in its first bytes, from
// Head; and whether an index node of the class was allocated, together with them
// (Arena.TryHoldBesideFirstNode). Only the publishing thread changes them, under the lock of the writes.
internal struct HeldNodeBlocks
{
    public int SizeClass;

    public int Target;

    public int Count;

    public ArenaAddress Head;

    public bool NodeAllocated;
}
