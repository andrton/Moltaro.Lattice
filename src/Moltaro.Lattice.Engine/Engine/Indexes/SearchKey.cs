using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Indexes;

// What a search compares the entries of an index with: the values of a key bound to the fields of the
// index (Access.Sets.IndexCriteria), one for each of its leading parts, and where it stands among the
// entries those parts equal: at an identity, so that the first entry at or after it is the first entry of
// the key whose identity is From or later (docs/design/ordered-index.md, "The search by a full key"), or
// before or after every one of them, an edge, for the start and the end of a walk ("How a range is
// walked"). An edge is an identity no root entry has, below or above every one (default, AfterEvery), so
// that the order compares the parts the key gives and then From. One rule more: a key of fewer parts than
// its index stands before a separator under the edge below every identity (IndexOrder.Compare).
//
// Made once for a round outside read protection. A scalar uses its own
// fixed or text scratch slot. A composite field uses one null bit and
// borrows the key already held by the bound, no matter how many parts
// the field contributes to an entry. A field past the fifth has nothing in
// the scratch and is read from the key at each comparison. Comparisons consume
// one part at a time. No scratch or allocation grows with the reference width
// or with the width of the key.
//
// The caller keeps the bound and the scratch alive for the round.
internal readonly ref struct SearchKey
{
    // The most UTF-8 bytes of the text of one String part that a step writes into the scratch on its
    // stack: it bounds the copy of the text of a key compared Ordinal in a UTF-8 database, part by part, and
    // nothing else. A part whose text takes these bytes or fewer is compared as bytes with the stored text;
    // a longer one has no bytes in the scratch and is compared decoded, a piece at a time, which needs no
    // copy on the stack and gives the same result, the order of the UTF-16 code units of the two texts
    // (ValueComparer). So a key of 256 bytes and one of 257 order and find as the oracle does,
    // also as a part of a composite key.
    public const int TextBytesPerPart = 256;

    // The scratch a search key takes at most: the null bitmap of its first five places; five parts of 16 bytes,
    // the widest a fixed-width value is stored at; the lengths of the bytes of five texts, and the bytes of five
    // texts.
    public const int ScratchBytes = TextBytesStart + (PlacesInScratch * TextBytesPerPart);

    // The places of a key that lie in the scratch: the four values of an Equal and the bound of a range after them.
    // A place after them is read from the key.
    private const int PlacesInScratch = 5;

    // One 16-byte slot for each logical field after the null bitmap.
    private const int FixedStart = 1;

    // Where the lengths of the UTF-8 bytes of the String parts lie in the scratch, after the fixed parts:
    // two bytes for each place, NoTextBytes for a part without bytes.
    private const int TextLengthsStart = FixedStart + (PlacesInScratch * 16);

    // Where the UTF-8 bytes of the String parts lie in the scratch: those of the part at place i from
    // TextBytesPerPart times i on.
    private const int TextBytesStart = TextLengthsStart + (PlacesInScratch * sizeof(ushort));

    // The length of a String part that has no UTF-8 bytes in the scratch.
    private const ushort NoTextBytes = ushort.MaxValue;

    private readonly ref readonly IndexKey _key;

    // The endpoint may hold either text or an already captured reference.
    private readonly IndexValue _next;

    // The null bitmap, the stored bytes of the fixed-width parts and the bytes of the texts, in the scratch.
    private readonly ReadOnlySpan<byte> _scratch;

    // A full key resumes at an identity in the run of equal entries.
    public SearchKey(IndexLayout layout, in IndexKey bound, RootHandle from, Span<byte> scratch)
        : this(layout, bound, null, nullNext: false, KeyEdgeEnum.BeforeEvery, scratch)
    {
        Debug.Assert(Parts == layout.Parts.Length);
        From = from;
    }

    // The search key of the leading parts of the bound key, for the start or the end of a walk: its values,
    // then at the place after them the bound of its range given, or a null when nullNext is set, and then
    // the edge, before or after every entry those parts equal (KeyEdgeEnum). A null at that place serves
    // one walk: a reverse walk of a range without an upper end starts at the last entry before the nulls
    // of the part of the range, since a null is in no range.
    public SearchKey(IndexLayout layout, in IndexKey bound, scoped in IndexBound? next, bool nullNext, KeyEdgeEnum edge, Span<byte> scratch)
    {
        _key = ref bound;
        From = edge == KeyEdgeEnum.BeforeEvery ? default : AfterEvery;
        _next = next.GetValueOrDefault().Held;
        var count = bound.Count;
        var fields = count + (next is not null || nullNext ? 1 : 0);
        Debug.Assert(fields <= layout.Index.Parts.Count);

        scratch[0] = 0;
        var physical = 0;
        var inScratch = Math.Min(fields, PlacesInScratch);
        for (var place = 0; place < inScratch; place++)
        {
            var value = place < count ? bound.ValueAt(place) : _next;
            ref readonly var part = ref layout.Parts[physical];
            if (value.IsNull)
            {
                scratch[0] |= (byte)(1 << place);
            }

            if (part.KeyPart >= 0)
            {
                physical += layout.Index.Parts[place].Field.Declaration.Target!.PrimaryKey.Count;
            }
            else
            {
                Write(layout, part, value, place, scratch);
                physical++;
            }
        }

        for (var place = PlacesInScratch; place < fields; place++)
        {
            physical += layout.Index.Parts[place].Field.Declaration.Target?.PrimaryKey.Count ?? 1;
        }

        Parts = physical;
        _scratch = scratch;
    }

    // The same key with the scratch it wrote, from another identity.
    private SearchKey(scoped in SearchKey key, RootHandle from)
    {
        _key = ref key._key;
        _next = key._next;
        _scratch = key._scratch;
        Parts = key.Parts;
        From = from;
    }

    // An identity above every identity a root entry has, the edge after every entry of a key: a slot is
    // below 2^31, so no handle has every bit set (RootHandle.Next).
    public static RootHandle AfterEvery { get; } = new(uint.MaxValue, uint.MaxValue);

    // The identity the key starts at: default, below every identity, for the first step of a search and for
    // the edge before every entry of a key; AfterEvery for the edge after every one.
    public RootHandle From { get; }

    // Physical parts covered by the leading fields. An edge always falls
    // between whole fields, never in the middle of a reference.
    public int Parts { get; }

    // The same key at the identity given.
    public SearchKey At(RootHandle identity) => new(this, identity);

    public bool IsNull(in EntryPart part) =>
        part.FieldPosition < PlacesInScratch
            ? (_scratch[0] & (1 << part.FieldPosition)) != 0
            : IsNullInKey(part.FieldPosition);

    // The caller has validated each integer against the field. Write it
    // in the declared width, regardless of the supplied integer type.
    // Inlined, as TryTextBytes is: without it the look at the place takes both over the inline budget of the JIT, and each
    // comparison of a part makes one call more (JIT listing of IndexOrder.CompareKey).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> FixedAt(in EntryPart part, Span<byte> scratch)
    {
        if (part.KeyPart < 0)
        {
            return part.FieldPosition < PlacesInScratch
                ? _scratch.Slice(FixedStart + (part.FieldPosition * 16), part.Width)
                : FixedInKey(part, scratch);
        }

        var bytes = scratch[..part.Width];
        StoredScalars.WriteKeyPart(bytes, part.Type, ValueAt(part.FieldPosition).Composite.Part(part.KeyPart));
        return bytes;
    }

    // The number of a key of an index of one number, its one part, at FixedStart (IndexOrder).
    public long Number => MemoryMarshal.Read<long>(_scratch.Slice(FixedStart, sizeof(long)));

    private IndexValue ValueAt(int field) => field < _key.Count ? _key.ValueAt(field) : _next;

    public ReadOnlySpan<char> TextAt(in EntryPart part) => part.TextOf(ValueAt(part.FieldPosition));

    // Only a scalar text can have its UTF-8 bytes in the scratch.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryTextBytes(in EntryPart part, out ReadOnlySpan<byte> bytes)
    {
        if (part.KeyPart >= 0 || part.FieldPosition >= PlacesInScratch)
        {
            bytes = default;
            return false;
        }

        var place = part.FieldPosition;
        var length = MemoryMarshal.Read<ushort>(_scratch[(TextLengthsStart + (place * sizeof(ushort)))..]);

        if (length == NoTextBytes)
        {
            bytes = default;

            return false;
        }

        bytes = _scratch.Slice(TextBytesStart + (place * TextBytesPerPart), length);

        return true;
    }

    // A field after those in the scratch, read from the key. Not inlined, as FixedInKey is not: the value they read would
    // lie in the frame of every comparison, which zeroes it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsNullInKey(int field) => ValueAt(field).IsNull;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReadOnlySpan<byte> FixedInKey(in EntryPart part, Span<byte> scratch) => part.FixedOf(ValueAt(part.FieldPosition), scratch);

    // Writes one scalar into the slot of its logical field.
    private static void Write(IndexLayout layout, in EntryPart part, in IndexValue value, int place, Span<byte> scratch)
    {
        if (part.IsText)
        {
            WriteTextBytes(layout, part, value, place, scratch);

            return;
        }

        var at = scratch.Slice(FixedStart + (place * 16), part.Width);

        if (value.IsNull)
        {
            at.Clear();
        }
        else
        {
            StoredScalars.WriteBound(at, part.Type, value);
        }
    }

    // Writes the UTF-8 bytes of the text of a String part into its place in the scratch, and their length,
    // or NoTextBytes when it has none (see the struct).
    private static void WriteTextBytes(IndexLayout layout, in EntryPart part, in IndexValue value, int place, Span<byte> scratch)
    {
        var length = NoTextBytes;

        if (!value.IsNull && layout.Encoding == LatticeStringEncodingEnum.Utf8 && !part.Comparison!.IgnoresCase)
        {
            var destination = scratch.Slice(TextBytesStart + (place * TextBytesPerPart), TextBytesPerPart);

            if (Utf8.FromUtf16(value.Text, destination, out _, out var written, replaceInvalidSequences: false) == OperationStatus.Done)
            {
                length = (ushort)written;
            }
        }

        MemoryMarshal.Write(scratch[(TextLengthsStart + (place * sizeof(ushort)))..], length);
    }
}
