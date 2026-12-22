using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Storage.Roots;

// The count of the table of root entries, the head of its list of free slots and the highest number given to a
// lifetime, on cache lines of their own (RootTable). The publishing thread changes them at every insert and delete, the
// number at every insert or, on a Durable master, every group, while every read loads the directory of pages; a store
// to a line other processors hold makes each of them load it again, so these do not share a line with it. They lie 128
// bytes into the struct and the struct ends 112 bytes after them. 256 bytes.
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct RootTableCounts
{
    [FieldOffset(128)]
    public int Count;

    [FieldOffset(132)]
    public uint FreeSlots;

    [FieldOffset(136)]
    public long LastNumber;
}
