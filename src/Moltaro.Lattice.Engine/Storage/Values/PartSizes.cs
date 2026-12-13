namespace Moltaro.Lattice.Storage.Values;

// The space for a sequence of complete parts, in units of its
// destination array. A single array needs no segment directory.
internal readonly struct PartSizes
{
    public long Length => throw new NotSupportedException();

    public int Segments => throw new NotSupportedException();

    public int SegmentLength => throw new NotSupportedException();
}
