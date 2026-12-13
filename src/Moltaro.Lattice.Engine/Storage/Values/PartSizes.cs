namespace Moltaro.Lattice.Storage.Values;

// The space for a sequence of complete parts, in units of its
// destination array. A single array needs no segment directory.
internal readonly struct PartSizes(long length, int segments = 0, int segmentLength = 0)
{
    public long Length { get; } = length;

    public int Segments { get; } = segments;

    public int SegmentLength { get; } = segmentLength;

    public long SegmentBytes<T>() where T : unmanaged =>
        PartBuffer<T>.SegmentBytes(Segments, SegmentLength);

    public T[][] AllocateSegments<T>()
    {
        var segments = new T[Segments][];
        for (var index = 0; index < segments.Length; index++)
        {
            segments[index] = new T[SegmentLength];
        }

        return segments;
    }
}
