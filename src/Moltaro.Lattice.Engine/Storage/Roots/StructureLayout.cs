using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// The compiled layout of one structure, the fields of a root or a collection entry. It packs
// the bitmap, fixed-width fields and descriptors in order, with the fields of owned values flattened
// into the same groups. The root's offsets include its block header. The offsets of a record count
// from the start of that record.
//
// The places table starts with the top-level members, indexed by ordinal for an entity or position
// zero for an element of a List or Set, or zero and one for the key and value of a Map. Each owned
// value's fields are in a run indexed by their ordinals (ChildOf). A collection place holds its
// entry layout (ElementOf). A composite reference shares its null bit with a run of scalar places
// in the order of its target key. These have no paths of their own. A separate run of descriptors
// lets the walk reach each owned block without searching the places.
//
// An entry layout determines the entries' form and maximum count. A packed record has
// no descriptors. A record with descriptors must fit whole in a chunk with room for its inline
// values. The layout checks these limits when compiled, before any data is written.
//
// Compiled with its RootLayout and then immutable. See docs/design/arena-protocol.md,
// "Stored structures and root transfer," for the bitmap, offsets and both List forms.
internal sealed class StructureLayout
{
    // The place at each position, and the declaration of what it holds: of its field, or of the element for
    // the one place of the record of an element.
    private readonly StoredField[] _places;

    private readonly LatticeValueDeclaration[] _declarations;

    // The first field of an owned value or first part of a composite reference.
    // A hidden part points back to its reference. Other places have -1.
    private readonly int[] _children;

    private readonly LatticeField[][]? _rootPaths;

    // For a List place, the layout of the record of its element; null for any other place.
    private readonly StructureLayout?[] _elements;

    // The positions of the places that are descriptors, in the order of their descriptors.
    private readonly int[] _descriptors;

    // Each place beneath a nullable owned value, with the null bit of the owned value right above it.
    private readonly (int Position, int Above)[] _beneath;

    // The positions of the places whose bytes can hold a value their type refuses (StoredScalars.CanRefuse).
    private readonly int[] _valuesToCheck;

    private StructureLayout(
        int start,
        StoredField[] places,
        LatticeValueDeclaration[] declarations,
        int[] children,
        LatticeField[][]? rootPaths,
        StructureLayout?[] elements,
        int[] descriptors,
        (int Position, int Above)[] beneath,
        int nullableCount,
        int descriptorOffset,
        int size,
        LatticeValueDeclaration? collection,
        bool holdsCollections)
    {
        Start = start;
        _places = places;
        _declarations = declarations;
        _children = children;
        _rootPaths = rootPaths;
        _elements = elements;
        _descriptors = descriptors;
        _beneath = beneath;
        _valuesToCheck = [.. Enumerable.Range(0, places.Length).Where(position => StoredScalars.CanRefuse(declarations[position]))];
        NullableCount = nullableCount;
        DescriptorOffset = descriptorOffset;
        Size = size;
        Collection = collection;
        HoldsCollections = holdsCollections;

        if (collection is null)
        {
            return;
        }

        if (DescriptorCount > 0)
        {
            RecordsPerChunk = ValueBlocks.ChunkPayload / (size + (ValueBlocks.InlineLimit * DescriptorCount));
            MostElements = RecordsPerChunk * ValueBlocks.MostChunks;
        }
        else
        {
            MostElements = ValueBlocks.MostValueBytes / size;
            Packed = collection.Map is not null ? PackedMap.For(this, collection) : PackedFor(collection.Element!);
        }

        if (collection.Type != LatticeFieldTypeEnum.List)
        {
            MostElements = Math.Min(MostElements, CollectionLookup.MostEntries);
            foreach (ref readonly var part in MemberParts)
            {
                if (part.Type == StoredTypeEnum.String)
                {
                    MemberHasText = true;
                    break;
                }
            }
        }
    }

    // Where the structure begins, as the offsets of its places count: 32, the header of the block, for a
    // root, whose offsets count from the start of its block; 0 for the record of an element, whose offsets
    // count from the start of the record.
    public int Start { get; }

    // The bytes of the structure: the null bitmap, the fixed-width fields and the descriptors. For the record
    // of an element, the stride of the records of its List.
    public int Size { get; }

    // How many bits the null bitmap has: one for each nullable field, each presence bit and each field
    // beneath a nullable owned value, and one for a nullable element.
    public int NullableCount { get; }

    // The bytes of the null bitmap, which begins at Start.
    public int NullBitmapLength => RootLayout.BitBytes(NullableCount);

    // Where the descriptors begin, counted as the offsets of the places are.
    public int DescriptorOffset { get; }

    // How many descriptors close the structure, those of its owned values included.
    public int DescriptorCount => _descriptors.Length;

    // Whether the structure holds a descriptor, and so whether a List of such records is of kind Records.
    public bool HoldsDescriptors => DescriptorCount > 0;

    // For the record of an element that holds descriptors: how many records one chunk holds, each with the
    // room of a value inline for each of its descriptors, ValueBlocks.ChunkPayload divided by Size plus
    // ValueBlocks.InlineLimit times DescriptorCount, rounded down; at least 1 by the rule of the schema
    // language. 0 for a record that holds no descriptor, whose List lies as bytes.
    public int RecordsPerChunk { get; }

    // For the record of an element: the most elements a List of such records holds, the bound of a List, a
    // fixed rule of the storage format as the bound of one String or Binary value is. For a record that holds
    // no descriptor, ValueBlocks.MostValueBytes divided by Size, rounded down; for one that holds descriptors,
    // RecordsPerChunk times ValueBlocks.MostChunks.
    public int MostElements { get; }

    // The collection whose entries have this layout. Null for the fields of a root.
    public LatticeValueDeclaration? Collection { get; }

    // For entries without descriptors: how their collection becomes packed bytes and back.
    public PackedElements? Packed { get; }

    // Whether the structure has a collection, including through an owned value. A write
    // checks its count before submission.
    public bool HoldsCollections { get; }

    public int CountEntries(object value)
    {
        if (Packed is { } packed)
        {
            return packed.Count(value);
        }

        return Collection!.Sequence is { } sequence ? sequence.Count(value) : ((IDictionary)value).Count;
    }

    public int StoredEntryCount(in ValueDescriptor descriptor) =>
        HoldsDescriptors ? (int)descriptor.Length : (int)descriptor.Length / Size;

    // The place at the position.
    public ref readonly StoredField Place(int position) => ref _places[position];

    // The table of the places itself, for the layout of a root, which finds a field of its entity type in it
    // by one index (RootLayout).
    public ImmutableArray<StoredField> SharedPlaces => ImmutableCollectionsMarshal.AsImmutableArray(_places);

    // The declaration of what the place at the position holds.
    public LatticeValueDeclaration DeclarationOf(int position) => _declarations[position];

    // The position of a field of the owned type of the owned place at the position.
    public int ChildOf(int position, LatticeField field) => _children[position] + field.Ordinal;

    // A reference is addressed as a whole. Only its storage uses the individual key parts.
    public ReadOnlySpan<StoredField> ReferenceParts(int position) =>
        _places.AsSpan(_children[position], _declarations[position].Target!.PrimaryKey.Count);

    public bool MemberHasText { get; }

    // The physical fields of a Map key or Set member, in declaration order.
    public ReadOnlySpan<StoredField> MemberParts => _places[0].Type == StoredTypeEnum.CompositeReference
        ? ReferenceParts(0)
        : _places.AsSpan(0, 1);

    // In a packed collection, all fixed fields of a reference are consecutive
    // in the same record. Its logical place has no byte width of its own.
    public ReadOnlyMemory<StoredField> PackedParts(int position) =>
        _places[position].Type == StoredTypeEnum.CompositeReference
            ? _places.AsMemory(_children[position], _declarations[position].Target!.PrimaryKey.Count)
            : default;

    public (int Offset, int Width) PackedSlice(int position)
    {
        ref readonly var place = ref _places[position];
        if (place.Type != StoredTypeEnum.CompositeReference)
        {
            return (place.Offset, place.Width);
        }

        var fields = ReferenceParts(position);
        return (fields[0].Offset, fields[^1].Offset + fields[^1].Width - fields[0].Offset);
    }

    public int KeyPartPosition(int reference, int index) => _children[reference] + index;

    // A wire ordinal names a path only in the flattened root.
    public LatticeField[]? RootPath(uint position) =>
        position < (uint)_rootPaths!.Length ? _rootPaths[(int)position] : null;

    // The layout of the record of the element of the List place at the position.
    public StructureLayout ElementOf(int position) => _elements[position]!;

    // The place of the descriptor at the index, 0 to DescriptorCount less one, in the order of the descriptors.
    public ref readonly StoredField DescriptorField(int index) => ref _places[_descriptors[index]];

    // Root edits address the entire reference. Each hidden text descriptor
    // follows the assignment of that reference, including a clear to null.
    public int RootDescriptorOwner(int index)
    {
        var position = _descriptors[index];
        return position < _rootPaths!.Length ? position : _children[position];
    }

    // The layout of the element of the descriptor at the index when it is a List; null otherwise.
    public StructureLayout? DescriptorElement(int index) => _elements[_descriptors[index]];

    // Every place beneath a nullable owned value, by its position, with the null bit of the owned value right
    // above it, which has one since it lies beneath a nullable owned value too or is one: what the bits of a
    // structure agree on (see the class). The bit of such a place is set while that owned value is absent, and
    // when it is present the bit of a place that is not nullable is clear. Empty for a structure that holds no
    // nullable owned value, a root of scalar fields among them.
    public ReadOnlySpan<(int Position, int Above)> Beneath => _beneath;

    // The places a structure received from another node or read from storage has its values checked at
    // (StoredScalars.Holds), in the order of their positions.
    public ReadOnlySpan<int> ValuesToCheck => _valuesToCheck;

    // The layout of the structure of the fields of an entity type, after the header of its root block. The
    // places the parts given lead to are parts of a secondary index, in a root or in the entry of a collection:
    // a field of an owned type that stands at two positions is indexed at the one its path names. Refuses,
    // with LatticeException, InvalidSchema and the entity type named, the record of an element of a List that
    // does not fit one chunk.
    public static StructureLayout OfRoot(LatticeEntityType entityType, IReadOnlyCollection<LatticeIndexPart> indexed) =>
        Compile(entityType, BlockHeader.Size, [.. entityType.Fields.Select(field => (field, field.Declaration))], indexed, collection: null);

    // The position of the place a path leads to, a path as LatticeIndexPart.Path gives one, from a member of
    // a root down through owned values; -1 when a step is not a field of the owned type of the step before it.
    // A field of an owned type is one object at every position of the type, so the place of a step is the
    // child of the place before it whose field is that very object.
    public int PositionOf(IReadOnlyList<LatticeField> path)
    {
        var position = path[0].Ordinal;

        if ((uint)position >= (uint)_rootPaths!.Length || !ReferenceEquals(_places[position].Field, path[0]))
        {
            return -1;
        }

        for (var step = 1; step < path.Count; step++)
        {
            if (_places[position].Type != StoredTypeEnum.Owned)
            {
                return -1;
            }

            position = ChildOf(position, path[step]);

            if ((uint)position >= (uint)_rootPaths.Length || !ReferenceEquals(_places[position].Field, path[step]))
            {
                return -1;
            }
        }

        return position;
    }

    // For the entry of a collection: the position of the value a part of an index over its members ends at.
    public int PositionOfMember(LatticeIndexPart part) => PositionOf(part, _children, inEntry: true);

    // The position of the place a part of an index leads to, down through owned values: in the entry of a collection the
    // value of a member, from the member its word names, since the key and the value of a Map name one field; in a root the
    // value itself, or the collection a part over members goes through.
    private static int PositionOf(LatticeIndexPart part, IReadOnlyList<int> children, bool inEntry)
    {
        var ofMembers = part.CollectionStep >= 0;
        var (position, step, end) = inEntry
            ? (part.Member == CollectionMemberEnum.Value ? 1 : 0, part.CollectionStep + 1, part.Path.Count)
            : (part.Path[0].Ordinal, 1, ofMembers ? part.CollectionStep + 1 : part.Path.Count);

        for (; step < end; step++)
        {
            position = children[position] + part.Path[step].Ordinal;
        }

        return position;
    }

    // The layout of the entry of a collection. Both members of a Map name the enclosing field. The parts indexed are those
    // that go through this collection.
    private static StructureLayout OfElement(LatticeEntityType entityType, LatticeField field, LatticeValueDeclaration declaration, IReadOnlyCollection<LatticeIndexPart> indexed)
    {
        (LatticeField Field, LatticeValueDeclaration Declaration)[] members = declaration.Map is null
            ? [(field, declaration.Element!)]
            : [(field, declaration.Key!), (field, declaration.Value!)];
        var element = Compile(entityType, 0, members, indexed, declaration);
        var room = element.Size + (element.HoldsDescriptors ? ValueBlocks.InlineLimit * element.DescriptorCount : 0);

        if (room > ValueBlocks.ChunkPayload)
        {
            throw new LatticeException(
                LatticeErrorEnum.InvalidSchema,
                $"The record of an element of the {declaration.Type} {entityType.Name}.{field.Name} takes {room} bytes with the room of its values inline, more than the {ValueBlocks.ChunkPayload} bytes of one chunk.");
        }

        return element;
    }

    private static StructureLayout Compile(
        LatticeEntityType entityType,
        int start,
        (LatticeField Field, LatticeValueDeclaration Declaration)[] members,
        IReadOnlyCollection<LatticeIndexPart> indexed,
        LatticeValueDeclaration? collection)
    {
        var fields = new List<(LatticeField Field, LatticeValueDeclaration Declaration)>();
        var children = new List<int>();
        var parents = new List<int>();
        var paths = new List<LatticeField[]>();

        // The positions: the members in a run, then the fields of every owned value among them in a run of
        // their own, recursively, each with the owned place it lies in, -1 for a member, and the path that
        // leads to it.
        int Allocate(IReadOnlyList<(LatticeField Field, LatticeValueDeclaration Declaration)> run, int parent, LatticeField[] above)
        {
            var first = fields.Count;

            foreach (var member in run)
            {
                fields.Add(member);
                children.Add(-1);
                parents.Add(parent);
                paths.Add([.. above, member.Field]);
            }

            for (var index = 0; index < run.Count; index++)
            {
                if (run[index].Declaration.Type == LatticeFieldTypeEnum.Owned)
                {
                    children[first + index] = Allocate([.. run[index].Declaration.OwnedType!.Fields.Select(field => (field, field.Declaration))], first + index, paths[first + index]);
                }
            }

            return first;
        }

        Allocate(members, -1, []);

        var inEntry = collection is not null;
        var indexedPlaces = indexed.ToLookup(part => PositionOf(part, children, inEntry));

        // The positions in the order of the paths of the field identities, each with whether a nullable owned
        // value lies above it.
        var inPathOrder = new List<(int Position, bool BeneathNullable)>();

        // Add storage positions after the last addressable path. Each part takes at least one
        // byte, so refuse an impossible expansion before materializing many copies of a wide key.
        void AddReference(int position, ReferenceTarget target)
        {
            var limit = collection is null ? Arena.MaxBlockSize - start : ValueBlocks.ChunkPayload;
            if (fields.Count - paths.Count > limit - target.PrimaryKey.Count)
            {
                throw new LatticeException(
                    LatticeErrorEnum.InvalidSchema,
                    $"The reference parts of {entityType.Name}.{fields[position].Field.Name} and its preceding fields exceed {limit} bytes.");
            }

            children[position] = fields.Count;
            foreach (var part in target.PrimaryKey)
            {
                inPathOrder.Add((fields.Count, false));
                parents.Add(position);
                children.Add(position);
                fields.Add((part, part.Declaration));
            }
        }

        void Order(int first, int count, bool beneathNullable)
        {
            foreach (var position in Enumerable.Range(first, count).OrderBy(position => fields[position].Field.Id))
            {
                inPathOrder.Add((position, beneathNullable));

                var declaration = fields[position].Declaration;

                if (declaration.Type == LatticeFieldTypeEnum.Owned)
                {
                    Order(children[position], declaration.OwnedType!.Fields.Count, beneathNullable || declaration.IsNullable);
                }
                else if (declaration.ScalarType == LatticeFieldTypeEnum.Reference)
                {
                    AddReference(position, declaration.Target!);
                }
            }
        }

        Order(0, members.Length, beneathNullable: false);

        var nullBits = new int[fields.Count];
        var nullableCount = 0;

        foreach (var (position, beneathNullable) in inPathOrder)
        {
            if (position >= paths.Count)
            {
                nullBits[position] = nullBits[parents[position]];
                continue;
            }

            nullBits[position] = fields[position].Declaration.IsNullable || beneathNullable ? nullableCount++ : StoredField.NoNullBit;
        }

        var beneath = inPathOrder
            .Where(entry => entry.BeneathNullable)
            .Select(entry => (entry.Position, Above: nullBits[parents[entry.Position]]))
            .ToArray();

        // The fixed-width places from the end of the bitmap, then the descriptors, each in the order of the paths.
        var places = new StoredField[fields.Count];
        var elements = new StructureLayout?[fields.Count];
        var descriptors = new List<int>();
        var offset = start + RootLayout.BitBytes(nullableCount);
        var collections = false;

        foreach (var (position, _) in inPathOrder)
        {
            var (field, declaration) = fields[position];
            var (type, width) = TypeOf(declaration);

            collections |= IsCollection(type);

            if (type is StoredTypeEnum.Owned or StoredTypeEnum.CompositeReference)
            {
                places[position] = new StoredField(field, declaration, type, 0, 0, nullBits[position], indexed: false, inEntry);
            }
            else if (!IsDescriptor(type))
            {
                places[position] = new StoredField(field, declaration, type, width, offset, nullBits[position], indexedPlaces.Contains(position), inEntry);
                offset = checked(offset + width);
            }
        }

        var descriptorOffset = offset;

        foreach (var (position, _) in inPathOrder)
        {
            var (field, declaration) = fields[position];
            var (type, width) = TypeOf(declaration);

            if (IsDescriptor(type))
            {
                // The reference determines placement. Its target's dictionary policy does not travel
                // with the text, but an indexed reference shares each long part with its index.
                var owner = position < paths.Count ? position : parents[position];
                places[position] = new StoredField(field, fields[owner].Declaration, type, width, offset, nullBits[position], indexedPlaces.Contains(owner), inEntry);
                descriptors.Add(position);
                offset = checked(offset + width);

                if (IsCollection(type))
                {
                    elements[position] = OfElement(entityType, field, declaration, [.. indexedPlaces[position]]);
                }
            }
        }

        return new StructureLayout(
            start,
            places,
            [.. fields.Select(member => member.Declaration)],
            [.. children],
            collection is null ? [.. paths] : null,
            elements,
            [.. descriptors],
            beneath,
            nullableCount,
            descriptorOffset,
            offset - start,
            collection,
            collections);
    }

    // How the elements of a packed List of the element declared become bytes: by the .NET type a record holds
    // for the element, chosen here once, when the schema is compiled, so that no write and no read chooses it.
    private PackedElements PackedFor(LatticeValueDeclaration element) => element.ScalarType switch
    {
        LatticeFieldTypeEnum.Owned => new PackedOwnedValues(this),
        LatticeFieldTypeEnum.Reference => ScalarsOf<PrimaryKey>(element),
        LatticeFieldTypeEnum.Boolean => ScalarsOf<bool>(element),
        LatticeFieldTypeEnum.Int8 => ScalarsOf<sbyte>(element),
        LatticeFieldTypeEnum.UInt8 => ScalarsOf<byte>(element),
        LatticeFieldTypeEnum.Int16 => ScalarsOf<short>(element),
        LatticeFieldTypeEnum.UInt16 => ScalarsOf<ushort>(element),
        LatticeFieldTypeEnum.Int32 => ScalarsOf<int>(element),
        LatticeFieldTypeEnum.UInt32 => ScalarsOf<uint>(element),
        LatticeFieldTypeEnum.Int64 => ScalarsOf<long>(element),
        LatticeFieldTypeEnum.UInt64 => ScalarsOf<ulong>(element),
        LatticeFieldTypeEnum.Float32 => ScalarsOf<float>(element),
        LatticeFieldTypeEnum.Float64 => ScalarsOf<double>(element),
        LatticeFieldTypeEnum.Decimal => ScalarsOf<decimal>(element),
        LatticeFieldTypeEnum.Guid => ScalarsOf<Guid>(element),
        LatticeFieldTypeEnum.DateTimeOffset => ScalarsOf<DateTimeOffset>(element),
        LatticeFieldTypeEnum.DateOnly => ScalarsOf<DateOnly>(element),
        LatticeFieldTypeEnum.TimeOnly => ScalarsOf<TimeOnly>(element),
        LatticeFieldTypeEnum.TimeSpan => ScalarsOf<TimeSpan>(element),
        _ => throw new UnreachableException($"An element of {element.Type} holds a descriptor, and its List lies as records."),
    };

    // The packed elements of a scalar element, of the type a record holds for it: the value alone, or, for a
    // nullable element, its null bit and the value at the place this layout gives it.
    private PackedElements ScalarsOf<TValue>(LatticeValueDeclaration element)
        where TValue : struct
    {
        Debug.Assert(typeof(TValue) == element.ValueType, "A record holds the element as the type its declaration names.");

        if (Collection!.Type == LatticeFieldTypeEnum.Set)
        {
            return new PackedSet<TValue>(this);
        }

        if (!element.IsNullable)
        {
            return new PackedScalars<TValue>(Size, PackedParts(0));
        }

        ref readonly var place = ref Place(0);

        return new PackedNullableScalars<TValue>(Size, Start + (place.NullBit / 8), (byte)(1 << (place.NullBit % 8)), PackedSlice(0).Offset, PackedParts(0));
    }

    private static bool IsDescriptor(StoredTypeEnum type) => type is StoredTypeEnum.String or StoredTypeEnum.Binary || IsCollection(type);

    private static bool IsCollection(StoredTypeEnum type) => type is StoredTypeEnum.List or StoredTypeEnum.Map or StoredTypeEnum.Set;

    // The stored type and the width of a value of the declaration.
    private static (StoredTypeEnum Type, int Width) TypeOf(LatticeValueDeclaration declaration) => declaration.ScalarType switch
    {
        LatticeFieldTypeEnum.Owned => (StoredTypeEnum.Owned, 0),
        LatticeFieldTypeEnum.Reference => (StoredTypeEnum.CompositeReference, 0),
        LatticeFieldTypeEnum.List => (StoredTypeEnum.List, ValueBlocks.DescriptorSize),
        LatticeFieldTypeEnum.String => (StoredTypeEnum.String, ValueBlocks.DescriptorSize),
        LatticeFieldTypeEnum.Binary => (StoredTypeEnum.Binary, ValueBlocks.DescriptorSize),
        LatticeFieldTypeEnum.Map => (StoredTypeEnum.Map, ValueBlocks.DescriptorSize),
        LatticeFieldTypeEnum.Set => (StoredTypeEnum.Set, ValueBlocks.DescriptorSize),
        LatticeFieldTypeEnum.Boolean => (StoredTypeEnum.Boolean, 1),
        LatticeFieldTypeEnum.Float32 => (StoredTypeEnum.Float32, 4),
        LatticeFieldTypeEnum.Float64 => (StoredTypeEnum.Float64, 8),
        LatticeFieldTypeEnum.Decimal => (StoredTypeEnum.Decimal, 16),
        LatticeFieldTypeEnum.Guid => (StoredTypeEnum.Guid, 16),
        LatticeFieldTypeEnum.DateTimeOffset => (StoredTypeEnum.DateTimeOffset, 8),
        LatticeFieldTypeEnum.DateOnly => (StoredTypeEnum.DateOnly, 4),
        LatticeFieldTypeEnum.TimeOnly => (StoredTypeEnum.TimeOnly, 8),
        LatticeFieldTypeEnum.TimeSpan => (StoredTypeEnum.TimeSpan, 8),
        LatticeFieldTypeEnum.Int8 => (StoredTypeEnum.SignedInteger, 1),
        LatticeFieldTypeEnum.UInt8 => (StoredTypeEnum.UnsignedInteger, 1),
        LatticeFieldTypeEnum.Int16 => (StoredTypeEnum.SignedInteger, 2),
        LatticeFieldTypeEnum.UInt16 => (StoredTypeEnum.UnsignedInteger, 2),
        LatticeFieldTypeEnum.Int32 => (StoredTypeEnum.SignedInteger, 4),
        LatticeFieldTypeEnum.UInt32 => (StoredTypeEnum.UnsignedInteger, 4),
        LatticeFieldTypeEnum.Int64 => (StoredTypeEnum.SignedInteger, 8),
        LatticeFieldTypeEnum.UInt64 => (StoredTypeEnum.UnsignedInteger, 8),
        _ => throw new ArgumentOutOfRangeException(nameof(declaration), declaration.ScalarType, "Not a type a structure stores."),
    };
}
