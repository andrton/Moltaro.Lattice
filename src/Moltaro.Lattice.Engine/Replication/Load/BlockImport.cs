using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Replication.Load;

// Checks and places one root received by a node. The caller uses the type id to pick the layout.
// The body starts at the layout version and carries the root payload and the data it names, in
// preorder (BlockExport). The check validates the whole body against the layout before it reaches
// the arena. Its scratch buffers are reused and describe the most recently checked root. The
// caller can read the key from that checked root before allocating a new one.
//
// Place makes prepared blocks with the same placement rules as RootWriter and NestedValues.
// The descriptors of values still to place are pending until their local locations are known.
// This lets the ownership walk free what was already placed if the operation stops. A budget
// refusal returns the null address and a native allocation failure propagates, both after cleanup.
// The caller decides how to handle a refusal and when to publish the root.
//
// The caller holds its node's writes lock through checking and placement. The layout, transfer
// checks and pending rule are in docs/design/arena-protocol.md, "Stored structures and root
// transfer."
//
// Its scratch arrays are charged to the budget of the arena from its construction until Dispose, and
// the starts of the descriptors from its construction when it is given their most, else when they grow
// (docs/design/storage-and-maintenance.md, "The memory budget").
internal sealed class BlockImport : IDisposable
{
    private const int PayloadLength = Arena.MaxBlockSize - BlockHeader.Size;

    private const int InlineLength = ValueBlocks.ChunkPayload / ValueBlocks.DescriptorSize;

    private readonly Arena _arena;

    // The root payload as received, checked here before any of it reaches the arena: at most the
    // payload of one block. Reused for every root, so a checked root is valid until the next check.
    private byte[] _payload;

    // One record of a collection, or the bits of one packed record, as received, while it is
    // checked: at most the payload of one chunk, by the rule of the schema language that a record fits one.
    private byte[] _record;

    // The values inline of the structures checked together, the root or the records of one block, each as its
    // location shifted by 7 bits and its length, at most 64, which a location of at most Arena.MaxBlockSize
    // leaves room for: as many as one block holds descriptors, the most such a group has by the layout (a root
    // fits one block; the records of a block of records hold 64 bytes of room for each of their descriptors in
    // one chunk). Sorted, they are in the order of their locations (CheckInline).
    private uint[] _inline;

    private int _inlineCount;

    // Where the value each descriptor of the root checked last names begins among its values out of line,
    // by the index of the descriptor; as long as the most descriptors a root checked had.
    private long[] _starts = [];

    // Reserved: the caller has reserved ScratchBytes and StartsBytes of the descriptors given, and the import
    // holds that charge from now on. Descriptors: the most a root it checks has, so that a check takes no memory;
    // 0 lets the starts grow with the roots.
    public BlockImport(Arena arena, bool reserved = false, int descriptors = 0)
    {
        ArgumentNullException.ThrowIfNull(arena);

        _arena = arena;
        var bytes = ScratchBytes + StartsBytes(descriptors);

        if (!reserved)
        {
            arena.Budget.Reserve(bytes);
        }

        try
        {
            _payload = new byte[PayloadLength];
            _record = new byte[ValueBlocks.ChunkPayload];
            _inline = new uint[InlineLength];
            _starts = descriptors == 0 ? [] : new long[descriptors];
        }
        catch
        {
            if (!reserved)
            {
                arena.Budget.Release(bytes);
            }

            throw;
        }
    }

    // The bytes of the scratch arrays, which the budget charges from the construction.
    public static long ScratchBytes =>
        MemoryBudget.ArrayBytes<byte>(PayloadLength) + MemoryBudget.ArrayBytes<byte>(ValueBlocks.ChunkPayload) +
        MemoryBudget.ArrayBytes<uint>(InlineLength);

    // The bytes of the starts of that many descriptors, which the budget charges as their array (Dispose).
    public static long StartsBytes(int descriptors) => descriptors == 0 ? 0 : MemoryBudget.ArrayBytes<long>(descriptors);

    // Releases the scratch arrays; the import is not used afterwards. A second call does nothing.
    public void Dispose()
    {
        if (_payload.Length == 0)
        {
            return;
        }

        _payload = [];
        _record = [];
        _inline = [];
        _arena.Budget.Release(ScratchBytes);
        _arena.Budget.Release(_starts);
        _starts = [];
    }

    // Adds the scratch arrays and the starts of the descriptors, until Dispose. The write executor gives its own
    // name as their owner, since its import belongs to no connection.
    public void ReportHeld(List<HeldArray> held, string owner = nameof(BlockImport))
    {
        if (_payload.Length != 0)
        {
            held.Add(new HeldArray(owner, typeof(byte), _payload.Length));
            held.Add(new HeldArray(owner, typeof(byte), _record.Length));
            held.Add(new HeldArray(owner, typeof(uint), _inline.Length));
        }

        if (_starts.Length != 0)
        {
            held.Add(new HeldArray(owner, typeof(long), _starts.Length));
        }
    }

    // Checks the root of the layout that the rest of the input holds, and nothing more (see the class),
    // with the input advanced to its end. ValidationFailed when a length, a count, a kind or a bit is not
    // valid; nothing is dereferenced before it is checked, and nothing is allocated. The layout is that of a
    // table of the node's own schema, which a received type id selects among them
    // (Engine.Entities.EntityTables).
    public ReceivedRoot Check(ref SequenceReader<byte> input, RootLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        var payloadLength = ReadPayload(ref input, layout);
        var values = input.UnreadSequence;

        CheckValuesOfRoot(layout, payloadLength, ref input);

        if (!input.End)
        {
            throw MoreThanDescribed(layout, input.Remaining);
        }

        return new ReceivedRoot(layout, payloadLength, values);
    }

    // Only the fixed-width key bytes from the canonical scratch of the root checked last.
    // The caller reads them before the scratch is reused.
    public ReadOnlySpan<byte> FixedKeyBytes(in ReceivedRoot root) =>
        FixedBytes(root.Layout.StoredFieldOf(root.Layout.EntityType.PrimaryKey[0]));

    private ReadOnlySpan<byte> FixedBytes(scoped in StoredField key)
    {
        Debug.Assert(key.Type is StoredTypeEnum.SignedInteger or StoredTypeEnum.UnsignedInteger or StoredTypeEnum.Guid);

        return _payload.AsSpan(key.Offset - BlockHeader.Size, key.Width);
    }

    // The loader retains every part. A forwarded request can instead compare
    // each part as it goes, without building a second copy of the key.
    public LatticeKeyPart KeyPart(in ReceivedRoot root, LatticeField field)
    {
        ref readonly var stored = ref root.Layout.StoredFieldOf(field);
        return stored.Type == StoredTypeEnum.String
            ? TextKey(root, field)
            : StoredScalars.ReadKeyPart(FixedBytes(stored), stored);
    }

    // A newer local root makes placement unnecessary. Every supplied entry still has to
    // be unique before any effect of its transaction can publish. The checked root and
    // its slices are only borrowed, leaving the caller's cursor and the arena untouched.
    public void CheckSkippedCollections(in ReceivedRoot root)
    {
        var layout = root.Layout;
        var structure = layout.Structure;
        if (!structure.HoldsCollections)
        {
            return;
        }

        var skipped = new SkippedCollections(layout.StringEncoding, _arena.HashSeed);
        var block = new ReadOnlySequence<byte>(_payload, 0, root.PayloadLength);
        for (var index = 0; index < structure.DescriptorCount; index++)
        {
            if (structure.DescriptorElement(index) is { } element)
            {
                ref readonly var place = ref structure.DescriptorField(index);
                if (place.Type == StoredTypeEnum.List && !element.HoldsCollections)
                {
                    continue;
                }

                var descriptor = ValueBlocks.Read(_payload.AsSpan(place.Offset - BlockHeader.Size));
                var values = root.OutOfLine.Slice(_starts[index]);
                skipped.Check(place, element, descriptor, block, ref values);
            }
        }
    }

    // The text key of the root checked last, as a new string decoded from the encoding of the
    // database, where the root holds it: inline in its payload, or out of line. ValidationFailed when it is
    // not well-formed in that encoding, as a key
    // received in a Delete is not (Engine.Entities.PrimaryKeys.ReadKey): a key that a master stores is
    // well-formed, since every write checks its text (docs/decisions/strings.md, "Input validity and
    // preservation"), so such a root did not come from one. The text bytes of other fields are placed as
    // received.
    public string TextKey(in ReceivedRoot root, LatticeField field)
    {
        var layout = root.Layout;
        ref readonly var stored = ref layout.StoredFieldOf(field);
        Debug.Assert(stored.Type == StoredTypeEnum.String);
        var descriptor = ValueBlocks.Read(_payload.AsSpan(stored.Offset - BlockHeader.Size));
        var bytes = descriptor.Kind == DescriptorKindEnum.Inline
            ? new ReadOnlySequence<byte>(_payload, (int)descriptor.Location - BlockHeader.Size, (int)descriptor.Length)
            : root.OutOfLine.Slice(_starts[(stored.Offset - layout.DescriptorOffset) / ValueBlocks.DescriptorSize], descriptor.Length);

        if (layout.StringEncoding == LatticeStringEncodingEnum.Utf8)
        {
            try
            {
                return Protocol.StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw Invalid(layout, $"the text of the field {field.Name} is not well-formed UTF-8 ({exception.Message})");
            }
        }

        if (bytes.Length % sizeof(char) != 0)
        {
            throw Invalid(layout, $"the text of the field {field.Name} has {bytes.Length} bytes, which are no UTF-16 code units.");
        }

        var text = string.Create((int)(bytes.Length / sizeof(char)), bytes, static (units, value) => value.CopyTo(MemoryMarshal.AsBytes(units)));

        if (!WellFormedText.IsWellFormed(text))
        {
            throw Invalid(layout, $"the text of the field {field.Name} is not well-formed UTF-16: it holds a surrogate without its pair.");
        }

        return text;
    }

    // Places the root checked last for the lifetime the handle names (see the class): the address of its
    // root block, prepared, with the bytes of the slots it took; the null address and 0 when the arena
    // refused it for its budget, with nothing of it left allocated.
    public ArenaAddress Place(in ReceivedRoot root, RootHandle handle, out long slotBytes)
    {
        var layout = root.Layout;

        slotBytes = 0;

        if (!_arena.TryAllocatePrepared(root.PayloadLength, BlockKindEnum.Root, handle, out var block))
        {
            return default;
        }

        _arena.Header(block).LayoutVersion = layout.LayoutVersion;

        var target = _arena.Payload(block);

        _payload.AsSpan(0, root.PayloadLength).CopyTo(target);
        PrepareDescriptors(layout.Structure, target);

        // The root block holds what it received: every value placed into it lies out of line, as it came.
        var holder = new ValueHolder(_arena, layout, handle, target, BlockHeader.Size, block, BlockHeader.Size + root.PayloadLength);
        var values = root.OutOfLine;

        try
        {
            PlaceValues(ref holder, layout.Structure, 0, ref values);
        }
        catch
        {
            RootStorage.Free(_arena, layout, block);
            throw;
        }

        if (holder.Refused)
        {
            RootStorage.Free(_arena, layout, block);

            return default;
        }

        slotBytes = Arena.BlockSizeFor(root.PayloadLength) + holder.SlotBytes;

        return block;
    }

    // Places the values of the structure at the offset at of the block of the holder whose descriptors are
    // pending (see the class), from the values given, which begin with the first of them, and leaves the
    // values after the last; nothing more once the arena refused a block (ValueHolder.Refused). A null value,
    // a value inline and an empty collection of records came whole with the structure. Inline Map
    // and Set entries still need the same uniqueness check as the placed entries.
    public static void PlaceValues(ref ValueHolder holder, StructureLayout structure, int at, ref ReadOnlySequence<byte> values)
    {
        for (var index = 0; index < structure.DescriptorCount && !holder.Refused; index++)
        {
            ref readonly var place = ref structure.DescriptorField(index);
            var offset = at + place.Offset;
            var pending = ResidentDescriptor.Read(holder.At(offset, ValueBlocks.DescriptorSize));

            if (place.Type is StoredTypeEnum.Map or StoredTypeEnum.Set)
            {
                if (pending.Kind != DescriptorKindEnum.Null || pending.Length != 0)
                {
                    PlaceCollection(ref holder, place, structure.DescriptorElement(index)!, offset, pending, ref values);
                }

                continue;
            }

            if (!ValueBlocks.IsPending(pending))
            {
                continue;
            }

            var length = (int)pending.Length;

            if (place.Type == StoredTypeEnum.List && structure.DescriptorElement(index) is { HoldsDescriptors: true } element)
            {
                PlaceRecords(ref holder, place, element, offset, length, ref values);

                continue;
            }

            var bytes = values.Slice(0, length);

            values = values.Slice(length);

            if (place.LiesInTextEntry(length))
            {
                holder.PlaceEntry(offset, bytes);
            }
            else
            {
                var source = ValueSource.Received(bytes);

                holder.PlaceBytes(place, offset, length, ref source);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PlaceCollection(ref ValueHolder holder, in StoredField place, StructureLayout element, int offset, in ValueDescriptor descriptor, ref ReadOnlySequence<byte> values)
    {
        var source = new ReceivedCollection(descriptor, values);
        NestedValues.PlaceCollection(ref holder, place, element, offset, element.StoredEntryCount(descriptor), ref source);
        values = source.Values;
    }

    // A List of records of count elements (ReceivedRecords), the values standing at the first of its blocks.
    // Not inlined: inlined, the source of its records grows the frame of PlaceValues, which every root a node
    // receives goes through (JIT listing of a Release build).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PlaceRecords(ref ValueHolder holder, in StoredField place, StructureLayout element, int offset, int count, ref ReadOnlySequence<byte> values)
    {
        var records = new ReceivedRecords(values);

        NestedValues.PlaceRecords(ref holder, place, element, offset, count, ref records);
        values = records.Values;
    }

    // The canonical structure has already been checked. Encode every slot before any placement:
    // on refusal the ownership walk reads the entire prepared structure as native storage,
    // including the inline, empty and pending slots that placement has yet to visit.
    public static void PrepareDescriptors(StructureLayout structure, Span<byte> bytes)
    {
        for (var index = 0; index < structure.DescriptorCount; index++)
        {
            var offset = structure.DescriptorField(index).Offset - structure.Start;
            var place = bytes[offset..];
            var descriptor = ValueBlocks.Read(place);
            if (NeedsPlacement(descriptor))
            {
                descriptor = new ValueDescriptor { Length = descriptor.Length };
            }

            ResidentDescriptor.Write(place, descriptor);
        }
    }

    // On the wire this descriptor names the value that follows its containing structure.
    private static bool NeedsPlacement(in ValueDescriptor descriptor) =>
        ValueBlocks.LiesOutOfLine(descriptor) || (descriptor.Kind == DescriptorKindEnum.Records && descriptor.Length != 0);

    private static LatticeException Invalid(RootLayout layout, string message) =>
        new(LatticeErrorEnum.ValidationFailed, $"A root of {layout.EntityType.Name} received from the master is not valid: {message}");

    // Refusals the check of every root can reach, their messages made here, so that the check of a root holds
    // no message of its own (JIT listing of a Release build).
    private static LatticeException MoreThanDescribed(RootLayout layout, long more) =>
        Invalid(layout, $"it has {more} bytes more than its root and its values describe.");

    private static LatticeException BeyondTheInput(RootLayout layout, in StoredField place, uint length, long left) =>
        Invalid(layout, $"the value of the field {place.Field.Name} takes {length} bytes, more than the {left} left.");

    private static LatticeException ValuesBeyondTheInput(RootLayout layout, long length, long left) =>
        Invalid(layout, $"its values out of line take {length} bytes, more than the {left} left.");

    private static LatticeException Refused(RootLayout layout, in StoredField place) =>
        Invalid(layout, $"the field {place.Field.Name} holds bytes that are no value of its type.");

    private static LatticeException NotAfterTheOneBefore(RootLayout layout, StoredField? collection, uint location, ulong end)
    {
        var block = collection is { } place ? $"a block of the records of the {place.Type} {place.Field.Name}" : "the root payload";
        return Invalid(layout, $"a value inline in {block} lies at {location}, where the values before it end at {end}: values inline lie one after the other.");
    }

    // Reads the layout version and the root payload into _payload after checking the structure of the root
    // (see the class), and returns the length of the payload; the input stands at the first value out of line.
    private int ReadPayload(ref SequenceReader<byte> input, RootLayout layout)
    {
        if (!input.TryReadLittleEndian(out int version) || (uint)version != layout.LayoutVersion)
        {
            throw Invalid(layout, $"its layout version is not {layout.LayoutVersion}.");
        }

        var fixedPart = RootReader.FixedPartLength(layout);

        if (input.Remaining < fixedPart)
        {
            throw Invalid(layout, $"it has {input.Remaining} bytes after its layout version, fewer than the {fixedPart} of its fixed part.");
        }

        var payload = _payload.AsSpan();

        input.UnreadSequence.Slice(0, fixedPart).CopyTo(payload);

        _inlineCount = 0;
        CheckStructure(layout, layout.Structure, payload[..fixedPart]);

        var payloadLength = CheckInline(layout, (ulong)layout.FixedSize, collection: null) - BlockHeader.Size;

        if (payloadLength > payload.Length || payloadLength > input.Remaining)
        {
            throw Invalid(layout, $"it has {input.Remaining} bytes after its layout version, fewer than its fixed part of {fixedPart} bytes and its values inline describe, {payloadLength}.");
        }

        input.UnreadSequence.Slice(fixedPart, payloadLength - fixedPart).CopyTo(payload[fixedPart..]);
        input.Advance(payloadLength);

        return (int)payloadLength;
    }

    // The values out of line of the root in _payload, in the order of its descriptors, each checked and passed
    // over (CheckValue), and where each begins kept for TextKey; each descriptor that names one is then left
    // pending (see the class).
    private void CheckValuesOfRoot(RootLayout layout, int payloadLength, ref SequenceReader<byte> input)
    {
        var structure = layout.Structure;
        var payload = _payload.AsSpan(0, payloadLength);
        var start = input.Consumed;

        if (_starts.Length < structure.DescriptorCount)
        {
            // The starts of the root checked last are not needed any more: the new array takes their place.
            var grown = _arena.Budget.Allocate<long>(structure.DescriptorCount);
            _arena.Budget.Release(_starts);
            _starts = grown;
        }

        var block = new ReadOnlySequence<byte>(_payload, 0, payloadLength);

        // The bytes of the values checked before the Strings and Binaries out of line since the input last
        // moved, and the bytes of those: they are passed over together, as all a root of scalar fields holds
        // out of line, and a collection is checked where it stands, with its entries.
        var checkedBytes = 0L;
        var passed = 0L;

        for (var index = 0; index < structure.DescriptorCount; index++)
        {
            ref readonly var place = ref structure.DescriptorField(index);
            var at = payload[(place.Offset - BlockHeader.Size)..];
            var received = ValueBlocks.Read(at);

            _starts[index] = checkedBytes + passed;

            if (structure.DescriptorElement(index) is not { } element)
            {
                if (!ValueBlocks.LiesOutOfLine(received))
                {
                    continue;
                }

                passed += received.Length;
            }
            else
            {
                Pass(layout, passed, ref input);
                passed = 0;
                CheckValue(layout, place, element, received, block, ref input);
                checkedBytes = input.Consumed - start;
            }

            if (NeedsPlacement(received))
            {
                ValueBlocks.WritePending(at, received.Length);
            }
        }

        Pass(layout, passed, ref input);
    }

    // Passes over that many bytes of values, which the input has to hold.
    private static void Pass(RootLayout layout, long length, ref SequenceReader<byte> input)
    {
        if (length > input.Remaining)
        {
            throw ValuesBeyondTheInput(layout, length, input.Remaining);
        }

        input.Advance(length);
    }

    // The value one descriptor of a structure names, its kind checked with the structure: a value out of line,
    // at most the bytes left, passed over, or a collection of records checked whole (CheckRecords).
    // Packed records with null bits are checked where they lie, inline or out of line.
    private void CheckValue(RootLayout layout, in StoredField place, StructureLayout? element, in ValueDescriptor descriptor, in ReadOnlySequence<byte> block, ref SequenceReader<byte> input)
    {
        switch (descriptor.Kind)
        {
            case DescriptorKindEnum.Inline when HasChecks(element):
                CheckPacked(layout, element, block.Slice((long)descriptor.Location - BlockHeader.Size, descriptor.Length));
                break;

            case DescriptorKindEnum.Block or DescriptorKindEnum.Chunked or DescriptorKindEnum.Text:
                if (descriptor.Length > input.Remaining)
                {
                    throw BeyondTheInput(layout, place, descriptor.Length, input.Remaining);
                }

                if (HasChecks(element))
                {
                    CheckPacked(layout, element, input.UnreadSequence.Slice(0, descriptor.Length));
                }

                input.Advance(descriptor.Length);
                break;

            case DescriptorKindEnum.Records when descriptor.Length > 0:
                CheckRecords(layout, place, element!, (int)descriptor.Length, ref input);
                break;
        }
    }

    // The records of a collection and what they hold, as the wire carries them: for each block of its
    // records, the records, which are checked as a structure is and give the length of the block, then the
    // values of the records, in their order.
    private void CheckRecords(RootLayout layout, in StoredField place, StructureLayout element, int count, ref SequenceReader<byte> input)
    {
        if ((long)count * element.Size > input.Remaining)
        {
            throw Invalid(layout, $"the {place.Type} {place.Field.Name} has {count} records of {element.Size} bytes, more than the {input.Remaining} bytes left.");
        }

        Span<byte> descriptor = stackalloc byte[ValueBlocks.DescriptorSize];

        for (var first = 0; first < count; first += element.RecordsPerChunk)
        {
            var records = Math.Min(element.RecordsPerChunk, count - first);
            var length = CheckBlockOfRecords(layout, place, element, records, input);

            if (length > input.Remaining)
            {
                throw Invalid(layout, $"a block of the records of the {place.Type} {place.Field.Name} takes {length} bytes, more than the {input.Remaining} left.");
            }

            var block = input.UnreadSequence.Slice(0, length);

            input.Advance(length);

            for (var record = 0; record < records; record++)
            {
                for (var index = 0; index < element.DescriptorCount; index++)
                {
                    ref readonly var field = ref element.DescriptorField(index);

                    block.Slice((record * element.Size) + field.Offset, ValueBlocks.DescriptorSize).CopyTo(descriptor);
                    CheckValue(layout, field, element.DescriptorElement(index), ValueBlocks.Read(descriptor), block, ref input);
                }
            }
        }
    }

    // The records of one block of records that begin the input, count of them, each checked as a structure
    // (CheckStructure), and the length of the block: the records and their values inline, which lie after the
    // records (CheckInline). The input is a copy, and stays where it was for the caller.
    private long CheckBlockOfRecords(RootLayout layout, in StoredField place, StructureLayout element, int count, SequenceReader<byte> input)
    {
        if ((long)count * element.Size > input.Remaining)
        {
            throw Invalid(layout, $"the {place.Type} {place.Field.Name} has {count} records of {element.Size} bytes left to read, more than the {input.Remaining} bytes left.");
        }

        var record = _record.AsSpan(0, element.Size);

        _inlineCount = 0;

        for (var index = 0; index < count; index++)
        {
            input.TryCopyTo(record);
            input.Advance(element.Size);
            CheckStructure(layout, element, record);
        }

        return CheckInline(layout, (ulong)(BlockHeader.Size + (count * element.Size)), place) - BlockHeader.Size;
    }

    // The values inline of the structures checked since _inlineCount was cleared (see the class): ordered by
    // their locations, each begins where the one before it ended, the first at the start given, where the
    // values of the block begin, its header counted. Returns the end of the last, where the block ends.
    // An empty value lies where the values before it
    // end, as a master places it; it names no byte.
    private long CheckInline(RootLayout layout, ulong start, StoredField? collection)
    {
        var spans = _inline.AsSpan(0, _inlineCount);

        spans.Sort();

        var end = start;

        foreach (var span in spans)
        {
            if (span >> 7 != end)
            {
                throw NotAfterTheOneBefore(layout, collection, span >> 7, end);
            }

            end += span & 0x7F;
        }

        return (long)end;
    }

    // Whether the packed records of the element have null bits or values to check.
    private static bool HasChecks([NotNullWhen(true)] StructureLayout? element) =>
        element is not null && (element.NullableCount > 0 || !element.ValuesToCheck.IsEmpty);

    // Checks the null bits and the values of the packed records. The checked descriptor ensures the length
    // holds a whole number of records.
    private void CheckPacked(RootLayout layout, StructureLayout element, in ReadOnlySequence<byte> bytes)
    {
        var reader = new SequenceReader<byte>(bytes);
        var record = _record.AsSpan(0, element.Size);

        while (!reader.End)
        {
            reader.TryCopyTo(record);
            reader.Advance(element.Size);
            CheckBits(layout, element, record[..element.NullBitmapLength]);
            CheckValues(layout, element, record);
        }
    }

    // One structure as it was received, a root payload or a record, whose bytes begin at its start (see the
    // class): its bits, and the kind of each descriptor against its place, each value inline added to those
    // CheckInline orders.
    private void CheckStructure(RootLayout layout, StructureLayout structure, ReadOnlySpan<byte> bytes)
    {
        var bitmap = bytes[..structure.NullBitmapLength];

        CheckBits(layout, structure, bitmap);
        CheckValues(layout, structure, bytes);

        for (var index = 0; index < structure.DescriptorCount; index++)
        {
            ref readonly var place = ref structure.DescriptorField(index);
            var descriptor = ValueBlocks.Read(bytes[(place.Offset - structure.Start)..]);

            if (place.IsNullable && IsSet(bitmap, place.NullBit))
            {
                if (descriptor.Kind != DescriptorKindEnum.Null || descriptor.Length != 0 || descriptor.Location != 0)
                {
                    throw Invalid(layout, $"the field {place.Field.Name} is null by its bit and has the descriptor of a value.");
                }

                continue;
            }

            var element = structure.DescriptorElement(index);

            if (!Describes(place, element, descriptor))
            {
                throw Invalid(layout, $"the field {place.Field.Name} has a descriptor of the kind {descriptor.Kind} with the length {descriptor.Length} and the location {descriptor.Location}, which does not describe a stored value of its storage.");
            }

            if (descriptor.Kind == DescriptorKindEnum.Inline)
            {
                _inline[_inlineCount++] = ((uint)descriptor.Location << 7) | descriptor.Length;
            }
        }
    }

    // Whether the descriptor of a value that is not null describes a value its place stores (see the class);
    // the element is the layout of the collection's entries. Inlined into the check of a structure, which
    // calls it for every descriptor (JIT listing of a Release build: called, one call a descriptor).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Describes(in StoredField place, StructureLayout? element, in ValueDescriptor descriptor)
    {
        var length = descriptor.Length;

        if (element is { HoldsDescriptors: true })
        {
            return descriptor.Kind == DescriptorKindEnum.Records && length <= element.MostElements && descriptor.Location == 0;
        }

        // Packed entries have the Binary shape. A hashed collection always sends them out of line.
        if (element is not null && (length % element.Size != 0 || length / element.Size > element.MostElements
            || (place.Type != StoredTypeEnum.List && descriptor.Kind == DescriptorKindEnum.Inline
                && length / element.Size > CollectionLookup.MostCompactEntries)))
        {
            return false;
        }

        var inEntry = place.LiesInTextEntry(length);

        return descriptor.Kind switch
        {
            DescriptorKindEnum.Inline => !inEntry && length <= ValueBlocks.InlineLimit && descriptor.Location <= Arena.MaxBlockSize,
            DescriptorKindEnum.Block => !inEntry && length is > 0 and <= ValueBlocks.SingleBlockLimit && descriptor.Location == 0,
            DescriptorKindEnum.Chunked => !inEntry && length is > ValueBlocks.SingleBlockLimit and <= ValueBlocks.MostValueBytes && descriptor.Location == 0,
            DescriptorKindEnum.Text => inEntry && length <= ValueBlocks.MostValueBytes && descriptor.Location == 0,
            _ => false,
        };
    }

    // The values of one structure that are not null, each one its type allows (StoredScalars.Holds), as the operands
    // of an update are checked: an index never compares bytes that no write could store.
    private static void CheckValues(RootLayout layout, StructureLayout structure, ReadOnlySpan<byte> bytes)
    {
        foreach (var position in structure.ValuesToCheck)
        {
            ref readonly var place = ref structure.Place(position);

            if (place.IsNullable && IsSet(bytes, place.NullBit))
            {
                continue;
            }

            if (!StoredScalars.Holds(bytes.Slice(place.Offset - structure.Start, place.Width), structure.DeclarationOf(position)))
            {
                throw Refused(layout, place);
            }
        }
    }

    // The bits of one structure (see the class): none set beyond those of the structure, and those beneath a
    // nullable owned value as a writer sets them (StructureLayout.Beneath).
    private static void CheckBits(RootLayout layout, StructureLayout structure, ReadOnlySpan<byte> bitmap)
    {
        for (var bit = structure.NullableCount; bit < structure.NullBitmapLength * 8; bit++)
        {
            if (IsSet(bitmap, bit))
            {
                throw Invalid(layout, $"its null bitmap sets the bit {bit}, beyond its {structure.NullableCount} nullable fields.");
            }
        }

        foreach (var (position, above) in structure.Beneath)
        {
            var isNull = IsSet(bitmap, structure.Place(position).NullBit);

            if (IsSet(bitmap, above) && !isNull)
            {
                throw Invalid(layout, $"the field {structure.Place(position).Field.Name} has a value inside an owned value that is absent by its bit.");
            }

            if (!IsSet(bitmap, above) && isNull && !structure.DeclarationOf(position).IsNullable)
            {
                throw Invalid(layout, $"the field {structure.Place(position).Field.Name} is not nullable and is null inside an owned value that is present.");
            }
        }
    }

    private static bool IsSet(ReadOnlySpan<byte> bitmap, int bit) => (bitmap[bit / 8] & (1 << (bit % 8))) != 0;
}
