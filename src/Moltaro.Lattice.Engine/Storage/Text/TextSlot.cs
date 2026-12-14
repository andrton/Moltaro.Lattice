namespace Moltaro.Lattice.Storage.Text;

// The hash links and ownership count are used only under Writes. The high
// bit of Next names the bucket generation. Links are dense ordinals plus one.
// A text of at most ShortBytes bytes is kept here too, so a lookup compares it
// without reading the arena.
internal struct TextSlot
{
    public const int ShortBytes = 16;

    public long References;
    public uint Hash;
    public uint Length;
    public uint Id;
    public uint Previous;
    public uint Next;
    public ShortText Short;
}
