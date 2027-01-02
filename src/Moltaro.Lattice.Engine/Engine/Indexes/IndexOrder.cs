using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Indexes;

// The order of the entries of one secondary index, and of a search key against them: part by part in the
// order of the index, each part by the comparison of its field, then by the identity, so that the entries
// of one key are a run ordered by the identity of their root entries. Keys are compared by their values,
// never by bytes in another order than theirs, through the one comparison service of the schema
// (ValueComparer; decisions on queries, Q07.3.6, and on strings, Q46); a null part comes after
// every value of its part and equals another null. Equal parts need not be the same bytes, as a text under
// another case: they are one key. A text compared Ordinal in a UTF-8 database is compared by its bytes
// where they lie, the copy in the entry or the text entry of a shared key, against the key of a search
// encoded once for the step (SearchKey.TryTextBytes), with the turn that makes their order that of the
// code units (ValueComparer.CompareUtf8Ordinal); every other text is read decoded, a piece at a time on
// the stack (Storage.Values.StoredTextReader). An index of one part never null whose stored form is a
// signed integer of 8 bytes compares that number without the loop over the parts (OneNumber). The rules
// and why they hold: docs/design/ordered-index.md, "Entries and their order".
//
// No state but what it is made with. A comparison allocates nothing and reads, inside the protection of
// reads or under the lock of the writes, only the entries it is given and the text entries they
// reference, which the node that holds them keeps from being freed.
internal sealed class IndexOrder
{
    private readonly IndexLayout _layout;

    private readonly Arena _arena;

    // Whether the index has one part, never null, stored as a signed integer of 8 bytes in the byte order
    // of the machine, whose order is the order of that number: an Int64 or an Enum over one, a
    // DateTimeOffset as its UTC ticks, a TimeOnly or a TimeSpan as its ticks (Storage.Values.StoredScalars,
    // ValueComparer.CompareStored). Its entry is the identity and the number, with no null
    // bitmap, and a search key holds the number as its one fixed part (SearchKey.Number).
    private readonly bool _oneNumber;

    // The parts of the index, which a search key of a full key gives every one of.
    private readonly int _parts;

    // The order of the entries of the layout, whose shared keys lie in the arena.
    public IndexOrder(IndexLayout layout, Arena arena)
    {
        _layout = layout;
        _arena = arena;
        _oneNumber = OneNumber(layout);
        _parts = layout.Parts.Length;
    }

    // The order of two entries of the index: below zero when the first comes first. For the publishing
    // thread, and for a reader that descends again at a fence, which is a copy of an entry.
    public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, ReadOnlySpan<byte[]> leftSegments = default)
    {
        var order = _oneNumber ? NumberOf(left).CompareTo(NumberOf(right)) : CompareKeys(left, right, leftSegments);

        return order != 0 ? order : IdentityOf(left).CompareTo(IdentityOf(right));
    }

    // Whether two entries have equal keys by the order, whatever their identities and their bytes.
    public bool SameKey(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        _oneNumber ? NumberOf(left) == NumberOf(right) : CompareKeys(left, right) == 0;

    // The order of a search key, with the identity it starts at or its edge, against an entry: below zero
    // when the key comes first. Only the leading parts the key gives are compared, then its identity, so a
    // key of fewer parts stands before or after every entry those parts equal, as its edge says
    // (SearchKey.From). A separator made between two keys holds the edge below every identity
    // (OrderedTree.SeparatorOf): a key of every part from that edge compares equal to it and descends
    // right of it, onto the first entry of its key, but a key of fewer parts stands before it, since entries
    // those parts equal may lie left of it, as PostgreSQL's _bt_compare counts a scan key above a truncated
    // pivot only when the key gives every attribute the pivot keeps (ordered-index.md, "Writes"). For a
    // reader inside the protection of reads. Inlined into the ends of a walk (IndexWalk) and the descent
    // (OrderedTree), so that an index of one number makes no call for it and any other one call, CompareKey
    // (JIT listing at full optimization).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Compare(scoped in SearchKey probe, ReadOnlySpan<byte> entry)
    {
        var order = _oneNumber && probe.Parts == 1 ? probe.Number.CompareTo(NumberOf(entry)) : CompareKey(probe, entry);

        if (order != 0)
        {
            return order;
        }

        order = probe.From.Packed.CompareTo(IdentityOf(entry));

        return order == 0 && probe.Parts < _parts ? -1 : order;
    }

    // Whether an entry has the parts the key gives, the last of them a beginning or not. For a condition by the beginning of a
    // text, which one comparison answers in place of one with each of its ends (SecondaryIndex).
    public bool HasParts(scoped in SearchKey probe, ReadOnlySpan<byte> entry) => CompareKey(probe, entry) == 0;

    // Whether the two roots contribute entries of equal keys by the order (CompareKeys). For the publishing
    // thread, which tells a key that moves from one equal by the order in other bytes
    // (SecondaryIndex.ChangeOf); under the lock of the writes. Inlined, so that a decision makes one call for
    // the comparison, not two.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SameKey(in RootReader left, in RootReader right) => CompareKeys(left, right) == 0;

    // The order of the keys two sources contribute to entries, read from their stored fields as the
    // entries would hold them: a copy of a text or the text entry its root references is the text the source
    // stores, and a fixed part its stored bytes; below zero when the first comes first. For the publishing
    // thread, which also sorts the values the changes of one publication set in a unique index
    // (Entities.ChangePublisher); under the lock of the writes. Allocates nothing.
    public int CompareKeys<TSource>(in TSource leftSource, in TSource rightSource)
        where TSource : struct, IKeySource, allows ref struct
    {
        // By reference: each call through the type parameter would copy a source taken as in.
        ref var left = ref Unsafe.AsRef(in leftSource);
        ref var right = ref Unsafe.AsRef(in rightSource);

        foreach (ref readonly var part in _layout.Parts)
        {
            var leftNull = left.IsNull(part.Stored);
            var rightNull = right.IsNull(part.Stored);
            int order;

            if (leftNull || rightNull)
            {
                order = NullOrder(leftNull, rightNull);
            }
            else if (part.IsText)
            {
                order = ValueComparer.CompareText(left.ReadText(part.Stored), right.ReadText(part.Stored), part.Comparison!);
            }
            else
            {
                order = ValueComparer.CompareStored(part.Type, left.StoredBytes(part.Stored), right.StoredBytes(part.Stored));
            }

            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }

    // For a search inside the protection of reads: whether the source, the current state of the entity an
    // entry of the run names, has the key of the search: whether the order of its key against the key of the
    // search is zero, part by part as the order compares an entry, with the stored values of the source in
    // place of the parts of an entry. Allocates nothing.
    public bool HasKey<TSource>(in TSource source, scoped in SearchKey key)
        where TSource : struct, IKeySource, allows ref struct
    {
        ref var stored = ref Unsafe.AsRef(in source);
        Span<byte> scratch = stackalloc byte[16];
        foreach (ref readonly var part in _layout.Parts)
        {
            var storedNull = stored.IsNull(part.Stored);
            var keyNull = key.IsNull(part);
            int order;

            if (storedNull || keyNull)
            {
                order = NullOrder(storedNull, keyNull);
            }
            else if (part.IsText)
            {
                order = CompareStoredText(part, ref stored, key);
            }
            else
            {
                order = ValueComparer.CompareStored(part.Type, stored.StoredBytes(part.Stored), key.FixedAt(part, scratch));
            }

            if (order != 0)
            {
                return false;
            }
        }

        return true;
    }

    // The order of two String parts of entries: of their bytes, for an Ordinal part of a UTF-8 database
    // whose texts lie in one place, and otherwise of their texts, a piece at a time (ValueComparer).
    private int CompareTexts(in EntryPart part, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (ComparesBytes(part)
            && IndexLayout.TryTextBytes(_arena, left, out var leftBytes)
            && IndexLayout.TryTextBytes(_arena, right, out var rightBytes))
        {
            return ValueComparer.CompareUtf8Ordinal(leftBytes, rightBytes);
        }

        return ValueComparer.CompareText(_layout.ReadText(_arena, left), _layout.ReadText(_arena, right), part.Comparison!);
    }

    // The order of the String part of a search key at the place given against the part of an entry: of
    // their bytes when the key has them (SearchKey.TryTextBytes) and the text of the entry lies in one place,
    // and otherwise of the stored text against the given one, turned around for the key.
    private int CompareText(in EntryPart part, scoped in SearchKey probe, ReadOnlySpan<byte> entry)
    {
        if (probe.TryTextBytes(part, out var given) && IndexLayout.TryTextBytes(_arena, entry, out var stored))
        {
            return ValueComparer.CompareUtf8Ordinal(given, stored);
        }

        return -ValueComparer.CompareText(_layout.ReadText(_arena, entry), probe.TextAt(part), part.Comparison!);
    }

    // The order of the String field of a source against the part of a search key at the place given, as
    // CompareText orders a part of an entry: the text the source stores is the text its entry holds.
    private static int CompareStoredText<TSource>(in EntryPart part, ref TSource stored, scoped in SearchKey key)
        where TSource : struct, IKeySource, allows ref struct
    {
        var descriptor = stored.ReadDescriptor(part.Stored);

        if (key.TryTextBytes(part, out var given) && !ValueBlocks.LiesInChunks(descriptor))
        {
            return ValueComparer.CompareUtf8Ordinal(stored.TextBytes(part.Stored, descriptor), given);
        }

        return ValueComparer.CompareText(stored.ReadText(part.Stored), key.TextAt(part), part.Comparison!);
    }

    // Whether a String part is compared as bytes: Ordinal in a UTF-8 database (ValueComparer).
    private bool ComparesBytes(in EntryPart part) => _layout.Encoding == LatticeStringEncodingEnum.Utf8 && !part.Comparison!.IgnoresCase;

    // Whether the layout is that of an index of one number (_oneNumber).
    private static bool OneNumber(IndexLayout layout)
    {
        var parts = layout.Parts;

        if (parts.Length != 1 || parts[0].NullBit != EntryPart.NoNullBit || parts[0].Width != sizeof(long))
        {
            return false;
        }

        return parts[0].Type is StoredTypeEnum.SignedInteger or StoredTypeEnum.DateTimeOffset or StoredTypeEnum.TimeOnly or StoredTypeEnum.TimeSpan;
    }

    // The number of an entry of an index of one number, after its identity.
    private static long NumberOf(ReadOnlySpan<byte> entry) => MemoryMarshal.Read<long>(entry[IndexLayout.IdentityBytes..]);

    // The identity of an entry as the number the order compares: the RootHandle it begins with.
    private static ulong IdentityOf(ReadOnlySpan<byte> entry) => MemoryMarshal.Read<ulong>(entry);

    // The order of two parts of which one at least is null: a null after every value, and equal to a null. For ValueOrder
    // and the four loops here, which stay four because each compares another pair: two entries, a search key and an entry,
    // two stored keys, a stored key and a search key.
    public static int NullOrder(bool leftNull, bool rightNull) => leftNull == rightNull ? 0 : leftNull ? 1 : -1;

    // The parts of two entries, one after the other (see the class).
    private int CompareKeys(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, ReadOnlySpan<byte[]> leftSegments = default)
    {
        var header = left;
        var leftOffset = IndexLayout.IdentityBytes + _layout.NullBitmapBytes;
        var rightOffset = leftOffset;

        foreach (ref readonly var part in _layout.Parts)
        {
            // Only a detached position on the left can have a tail.
            // Its first segment keeps the bitmap for every part.
            if (leftOffset == left.Length)
            {
                left = PartBuffer<byte>.Used(leftSegments[0]);
                leftSegments = leftSegments[1..];
                leftOffset = 0;
            }

            var leftNull = _layout.IsNull(header, part);
            var rightNull = _layout.IsNull(right, part);
            int order;

            if (leftNull || rightNull)
            {
                order = NullOrder(leftNull, rightNull);
            }
            else if (part.IsText)
            {
                order = CompareTexts(part, left[leftOffset..], right[rightOffset..]);
            }
            else
            {
                order = ValueComparer.CompareStored(part.Type, left.Slice(leftOffset, part.Width), right.Slice(rightOffset, part.Width));
            }

            if (order != 0)
            {
                return order;
            }

            // Either entry may be one a search holds in detached form (IndexLayout.Detach).
            leftOffset += part.IsText ? IndexLayout.TextPartBytes(left[leftOffset..]) : part.Width;
            rightOffset += part.IsText ? IndexLayout.TextPartBytes(right[rightOffset..]) : part.Width;
        }

        return 0;
    }

    // The parts a search key gives against those of an entry (see the class): the fixed parts of the key
    // are stored values in its scratch, its texts as they were given. To the upper end of a beginning every text that begins
    // with it is equal; the key is asked whether it is one only once its text is found to end where that of the entry goes on.
    private int CompareKey(scoped in SearchKey probe, ReadOnlySpan<byte> entry)
    {
        var parts = _layout.Parts;
        var offset = IndexLayout.IdentityBytes + _layout.NullBitmapBytes;

        Span<byte> scratch = stackalloc byte[16];
        for (var place = 0; place < probe.Parts; place++)
        {
            ref readonly var part = ref parts[place];
            var probeNull = probe.IsNull(part);
            var entryNull = _layout.IsNull(entry, part);
            int order;

            if (probeNull || entryNull)
            {
                order = NullOrder(probeNull, entryNull);
            }
            else if (part.IsText)
            {
                order = CompareText(part, probe, entry[offset..]);
            }
            else
            {
                order = ValueComparer.CompareStored(part.Type, probe.FixedAt(part, scratch), entry.Slice(offset, part.Width));
            }

            if (order != 0)
            {
                return order == ValueComparer.LeftEndsFirst && probe.EndsBeginning(part) ? 0 : order;
            }

            offset += part.IsText ? IndexLayout.TextPartBytes(entry[offset]) : part.Width;
        }

        return 0;
    }
}
