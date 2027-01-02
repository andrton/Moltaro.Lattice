using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Entities;

// What a search remembers between two steps when more than one entity can match: the keys it has returned or passed over by
// Offset, the entry it stands after, which owns its text, and the bytes its answer holds. A step stages, and the search
// commits once the entity is built. Managed memory of the one search, counted against the memory limit of a read
// (docs/design/ordered-index.md, "How a range is walked").
internal sealed class WalkProgress
{
    // The capacity of the first arrays of the entries: enough for an entry of fixed parts of most indexes.
    private const int FirstEntryBytes = 64;

    private Array _last = Array.Empty<byte>();

    private int _lastLength;

    private Array _staged = Array.Empty<byte>();

    private int _stagedLength = -1;

    private bool _keyStaged;

    private long _stagedHeld;

    // The progress of a walk of the entity type whose primary keys are given, that has returned nothing.
    public WalkProgress(in PrimaryKeys keys) => Returned = new ReturnedKeys(keys);

    // The primary keys the walk has returned or passed over.
    public ReturnedKeys Returned { get; }

    // The entry the walk stands after, in detached form with the identity the step gave it; empty before it
    // has committed one.
    public ReadOnlySpan<byte> Last => _last is byte[] flat
        ? flat.AsSpan(0, _lastLength)
        : PartBuffer<byte>.Used(((byte[][])_last)[0]);

    public ReadOnlySpan<byte[]> LastSegments => _last is byte[][] segments ? segments.AsSpan(1) : default;

    public static int CapacityFor(int current, int length) =>
        (int)Math.Min(Array.MaxLength, Math.Max(Math.Max(FirstEntryBytes, 2L * current), length));

    // The returned keys and both buffers, including any segment directories.
    public long Bytes => Returned.Bytes + EntryBytes;

    private long EntryBytes => PartBuffer<byte>.Bytes(_last) + PartBuffer<byte>.Bytes(_staged);

    public long Held { get; private set; }

    public bool HasRoomFor(PartSizes size) => size.Length == 0 || PartBuffer<byte>.Fits(_staged, size);

    // Whether the room for the entry would take the place of what is there and not grow it, since one of the two is in segments:
    // neither takes an entry of the other (PartBuffer.Fits).
    public bool ReplacesRoomFor(PartSizes entry) => entry.Segments != 0 || _staged is not byte[];

    // The peak of making room for the key, then for the position.
    // The buffers replaced by a growth are still live during it.
    public long BytesWithRoomFor(PartSizes? key, PartSizes entry)
    {
        var after = Returned.Bytes;
        var peak = key is { } size ? Returned.BytesWithRoomFor(size, out after) : after;
        if (!HasRoomFor(entry))
        {
            var added = entry.Segments == 0
                ? (GrowsBoth ? 2L : 1L) * NewCapacity(entry)
                : entry.SegmentBytes<byte>();
            peak = Math.Max(peak, after + added);
        }

        return checked(Held + EntryBytes + peak);
    }

    // Ordinary buffers grow together. After a segmented position,
    // a small staging buffer need not match a much larger last one.
    private bool GrowsBoth => _last is byte[] last && _staged is byte[] staged && last.Length == staged.Length;

    private int NewCapacity(PartSizes size) =>
        CapacityFor(_staged is byte[] flat ? flat.Length : 0, checked((int)size.Length));

    // Outside read protection, once the search has admitted the peak.
    public void MakeRoom(PartSizes? key, PartSizes entry)
    {
        if (key is { } size)
        {
            Returned.MakeRoom(size);
        }

        if (HasRoomFor(entry))
        {
            return;
        }

        if (entry.Segments != 0)
        {
            _staged = entry.AllocateSegments<byte>();
        }
        else
        {
            var capacity = NewCapacity(entry);
            var staged = new byte[capacity];
            if (GrowsBoth)
            {
                var last = new byte[capacity];
                Last.CopyTo(last);
                _last = last;
            }

            _staged = staged;
        }
    }

    public void StageEntry(IndexLayout layout, Arena arena, ReadOnlySpan<byte> entry, RootHandle identity, PartSizes size)
    {
        layout.Detach(arena, entry, _staged, identity);
        _stagedLength = size.Segments == 0 ? checked((int)size.Length) : 0;
    }

    // A round stopped before this entry. Move only the position, never
    // publishing the key or answer of a previous failed build.
    public void StandAt(IndexLayout layout, Arena arena, ReadOnlySpan<byte> entry, RootHandle identity, PartSizes size)
    {
        StageEntry(layout, arena, entry, identity, size);
        CommitPosition();
    }

    public void StageKey(uint hash, in RootReader stored, PartSizes size)
    {
        Returned.Stage(hash, stored, size);
        _keyStaged = true;
    }

    // Stages everything stored for the entity the step is about to return, for the answer of Find with options.
    public void StageHeld(long bytes) => _stagedHeld = bytes;

    // Remembers at once the key of an entity the walk passes over by Offset, which the returned keys have
    // room for.
    public void Remember(uint hash, in RootReader stored, PartSizes size)
    {
        Returned.Stage(hash, stored, size);
        Returned.Commit();
    }

    // Adds bytes the answer of Find with options holds: the capacity its list grows by, before it grows.
    public void Hold(long bytes) => Held += bytes;

    // The entity the last step staged was built and is returned: the walk stands after its entry, and
    // remembers its key and what is stored for it.
    public void Commit()
    {
        if (_stagedLength >= 0)
        {
            CommitPosition();
        }

        if (_keyStaged)
        {
            Returned.Commit();
            _keyStaged = false;
        }

        Held += _stagedHeld;
        _stagedHeld = 0;
    }

    // Stands before the first entry again, for the next value of a set (IndexSearch.StartOver), and keeps the keys and what
    // the answer holds.
    public void StartOver()
    {
        _lastLength = 0;

        if (_last is not byte[])
        {
            _last = Array.Empty<byte>();
        }
    }

    private void CommitPosition()
    {
        (_last, _staged) = (_staged, _last);
        _lastLength = _stagedLength;
        _stagedLength = -1;
    }
}
