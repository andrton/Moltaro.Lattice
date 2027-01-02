using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Entities;

// The keys one enumeration or one search has returned, so that it returns none twice: a table of places that holds the
// integer and Guid keys, and chunks for the text of the others. Why the key is what is remembered, how it lies in memory and
// what of it counts against a read limit: docs/design/ordered-index.md, "The keys a read has returned". Managed memory of
// its one owner, which points at nothing of the engine's.
internal sealed class ReturnedKeys
{
    // The places of the first table.
    private const long FirstPlaces = 16;

    // The places of a page, as a power of two: 2^20, 8 MiB of one-word places or 16 MiB of two-word
    // ones.
    private const int PageBits = 20;

    private const long PagePlaces = 1L << PageBits;

    private const long PageMask = PagePlaces - 1;

    // The code units of the first chunk of text, and of a chunk at most but for a key longer than that.
    private const int FirstChunk = 256;

    private const int MostChunk = 32 * 1024;

    // The primary keys of the entity type, which know how a key is stored and hashed: a copy made once,
    // which is the same keys (PrimaryKeys).
    private readonly PrimaryKeys _keys;

    private readonly KeyKindEnum _kind;

    private readonly LatticeField _key;

    // The words of a place: 1 for an integer key, 2 for a Guid or a String key.
    private readonly int _wordsPerPlace;

    // The pages of the places, empty until the first key has room, and how many places they hold: 0
    // or a power of two.
    private long[][] _pages = [];

    private long _places;

    // The keys in the places.
    private long _count;

    // Whether the key whose words are all 0 has been returned; it has no place.
    private bool _holdsZero;

    // The committed chunks, then at most one reservation for staging.
    // _used is the end of the last committed flat chunk.
    private Array?[] _chunks = [];

    private int _chunkCount;

    private int _used;

    // The bytes of the chunks and of their list.
    private long _textBytes;

    // The staged words and hash, and the used length of a flat key.
    private long _first;

    private long _second;

    private uint _hash;

    private int _length;

    public ReturnedKeys(in PrimaryKeys keys)
    {
        _keys = keys;
        _kind = keys.KeyKind;
        _key = keys.Field;
        _wordsPerPlace = _kind == KeyKindEnum.Integer ? 1 : 2;
    }

    // The places a table needs for count keys when it has places now: those while count takes at most
    // three quarters of them, otherwise twice as many, and FirstPlaces for the first key. In longs:
    // fewer than 2^31 keys need at most 2^32 places.
    public static long PlacesFor(long count, long places)
    {
        if (places == 0)
        {
            return FirstPlaces;
        }

        return count <= places / 4 * 3 ? places : 2 * places;
    }

    // There is at most one slot per returned key and one for the key
    // being staged. Even the last slot of the root table fits.
    public static int NextDirectoryLength(int length) => (int)Math.Clamp(2L * length, 1, Array.MaxLength);

    // The pages that hold the places, a power of two of them, and the words of each page.
    public static (int Pages, int WordsPerPage) PagesFor(long places, int wordsPerPlace) =>
        places <= PagePlaces
            ? (1, (int)places * wordsPerPlace)
            : ((int)(places >> PageBits), (int)PagePlaces * wordsPerPlace);

    // The bytes of the pages of the places and of their list, as the memory limit counts them.
    public static long PlaceBytes(long places, int wordsPerPlace) =>
        (places * wordsPerPlace * sizeof(long)) + ((long)PagesFor(places, wordsPerPlace).Pages * sizeof(long));

    // The bytes it holds now, as the memory limit counts them: its places with the list of their pages, and
    // its chunks of text with their list.
    public long Bytes => (_places == 0 ? 0 : PlaceBytes(_places, _wordsPerPlace)) + _textBytes;

    // Whether the key the root stores has been returned. The hash is the one of the entry of the index
    // that led to the root. Inside the protection of reads, as the root reader is.
    // Inlined into the step of a search, whose inline budget left it out of line (JIT listing of EntityTable.Step).
    // Once the search remembers keys, a step asks it for each match, and over members for each entity it meets.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(uint hash, in RootReader stored)
    {
        if (_kind is KeyKindEnum.Text or KeyKindEnum.Composite)
        {
            return FindChunkKey(hash, stored);
        }

        var (first, second) = _keys.StoredWords(stored);

        return first == 0 && second == 0 ? _holdsZero : Find(hash, first, second);
    }

    // Whether the key can be staged without allocating. The size is in
    // code units, zero for keys held entirely in the places.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasRoomFor(in RootReader stored, out PartSizes size)
    {
        size = _keys.ReturnedSize(stored, Array.MaxLength);

        return PlacesFor(_count + 1, _places) == _places && Fits(size);
    }

    public long BytesWithRoomFor(int bound) => BytesWithRoomFor(new PartSizes(bound));

    public long BytesWithRoomFor(PartSizes size) => BytesWithRoomFor(size, out _);

    // Count the peak of the three moments of MakeRoom and also what
    // remains live for the subsequent growth of the detached position.
    public long BytesWithRoomFor(PartSizes size, out long after)
    {
        var places = PlacesFor(_count + 1, _places);
        var held = _places == 0 ? 0 : PlaceBytes(_places, _wordsPerPlace);
        var grown = places == _places ? held : PlaceBytes(places, _wordsPerPlace);

        // The places double: the old ones beside the new, with the text.
        after = grown + _textBytes;
        var most = (places == _places ? 0 : held) + after;

        if (Fits(size))
        {
            return most;
        }

        if (_chunkCount == _chunks.Length)
        {
            // The old list, which the text counts, beside the new one.
            var list = (long)NextDirectoryLength(_chunks.Length) * IntPtr.Size;
            most = Math.Max(most, after + list);
            after += list - ((long)_chunks.Length * IntPtr.Size);
        }

        // Replacing an uncommitted chunk holds both until the swap.
        after += size.Segments == 0 ? 2L * NextChunkLength(size) : size.SegmentBytes<char>();
        most = Math.Max(most, after);
        after -= PendingBytes();

        return most;
    }

    // Outside read protection: grow the places, then the directory,
    // then reserve the next chunk. BytesWithRoomFor counts this order.
    public void MakeRoom(PartSizes size)
    {
        var places = PlacesFor(_count + 1, _places);

        if (places != _places)
        {
            Grow(places);
        }

        if (!Fits(size))
        {
            AddChunk(size);
        }
    }

    // Inside read protection, write into existing room only. A chunk
    // outside the committed range can be overwritten until Commit.
    public void Stage(uint hash, in RootReader stored, PartSizes size)
    {
        _hash = hash;

        if (_kind is KeyKindEnum.Integer or KeyKindEnum.Guid)
        {
            (_first, _second) = _keys.StoredWords(stored);
            return;
        }

        var location = 0L;
        _length = 0;
        if (size.Length != 0)
        {
            var tail = FitsTail(size);
            var index = tail ? _chunkCount - 1 : _chunkCount;
            var start = tail ? _used : 0;
            var chunk = _chunks[index]!;
            _length = _kind == KeyKindEnum.Text
                ? stored.ReadText(_key).Read(((char[])chunk).AsSpan(start, (int)size.Length))
                : _keys.CopyReturned(stored, chunk, start);
            location = ((long)index << 32) | (uint)start;
        }

        _first = (long)(((ulong)hash << 32) | (uint)_length);
        _second = location + 1;
    }

    // Remembers the integer or Guid key of the words and the hash given, which this does not hold and has
    // room for: the key a walk kept of its first entity before it made this set (FirstKey).
    public void Add(uint hash, long first, long second)
    {
        _hash = hash;
        (_first, _second) = (first, second);
        Commit();
    }

    // Remembers the key staged last; once for each Stage.
    public void Commit()
    {
        if (_kind is KeyKindEnum.Text or KeyKindEnum.Composite)
        {
            if (_length != 0 || _kind == KeyKindEnum.Composite)
            {
                var location = _second - 1;
                _chunkCount = (int)(location >> 32) + 1;
                _used = (int)(uint)location + _length;
            }

            // A smaller replacement may have fit the committed tail.
            if (_chunkCount < _chunks.Length && _chunks[_chunkCount] is not null)
            {
                _textBytes -= PendingBytes();
                _chunks[_chunkCount] = null;
            }
        }
        else if (_first == 0 && _second == 0)
        {
            _holdsZero = true;

            return;
        }

        Place(_pages, _places, _hash, _first, _second);
        _count++;
    }

    // Lets go of every key: for an enumeration that failed and returns nothing more.
    public void Clear()
    {
        _pages = [];
        _places = 0;
        _count = 0;
        _holdsZero = false;
        _chunks = [];
        _chunkCount = 0;
        _used = 0;
        _textBytes = 0;
    }

    // The page that holds a place, and the index of the first word of the place in it.
    private long[] PageOf(long[][] pages, long place, out int word)
    {
        word = (int)(place & PageMask) * _wordsPerPlace;

        return pages[(int)(place >> PageBits)];
    }

    // Whether the integer or Guid key with the words, which are not both 0, has a place.
    private bool Find(uint hash, long first, long second)
    {
        var mask = _places - 1;

        if (mask < 0)
        {
            return false;
        }

        for (var place = hash & mask; ; place = (place + 1) & mask)
        {
            var page = PageOf(_pages, place, out var word);
            var held = page[word];
            var heldSecond = _wordsPerPlace == 1 ? 0 : page[word + 1];

            if (held == first && heldSecond == second)
            {
                return true;
            }

            if (held == 0 && heldSecond == 0)
            {
                return false;
            }
        }
    }

    // Every collision needs a comparison of the actual key, even
    // when the declared text comparisons admit different spellings.
    private bool FindChunkKey(uint hash, in RootReader stored)
    {
        var mask = _places - 1;

        if (mask < 0)
        {
            return false;
        }

        for (var place = hash & mask; ; place = (place + 1) & mask)
        {
            var page = PageOf(_pages, place, out var word);
            var head = page[word];
            var location = page[word + 1];

            if (location == 0)
            {
                return false;
            }

            if ((uint)((ulong)head >> 32) == hash && Matches(stored, head, location))
            {
                return true;
            }
        }
    }

    private bool Matches(in RootReader stored, long head, long location)
    {
        var length = (int)(uint)head;
        var at = location - 1;
        var index = (int)(at >> 32);
        var start = (int)(uint)at;

        if (_kind == KeyKindEnum.Composite)
        {
            return _keys.MatchesReturned(stored, _chunks[index]!, start, length);
        }

        ReadOnlySpan<char> text = length == 0 ? [] : ((char[])_chunks[index]!).AsSpan(start, length);
        return ValueComparer.TextEquals(stored.ReadText(_key), _key.Declaration, text);
    }

    // Moves every key into new pages of the given places, by its hash.
    private void Grow(long places)
    {
        var (pageCount, wordsPerPage) = PagesFor(places, _wordsPerPlace);
        var grown = new long[pageCount][];

        for (var page = 0; page < grown.Length; page++)
        {
            grown[page] = new long[wordsPerPage];
        }

        for (var place = 0L; place < _places; place++)
        {
            var page = PageOf(_pages, place, out var word);
            var first = page[word];
            var second = _wordsPerPlace == 1 ? 0 : page[word + 1];

            if (first != 0 || second != 0)
            {
                Place(grown, places, HashOfPlace(first, second), first, second);
            }
        }

        _pages = grown;
        _places = places;
    }

    // The hash a key in a place was placed by: for an integer or a Guid key the function of the
    // primary index, for a String key the one its place holds.
    private uint HashOfPlace(long first, long second) => _kind switch
    {
        KeyKindEnum.Integer => _keys.IntegerHash(first),
        KeyKindEnum.Guid => _keys.GuidHash(first, second),
        _ => (uint)((ulong)first >> 32),
    };

    // Writes the words of a key into the first empty place of the pages from the one its hash gives.
    private void Place(long[][] pages, long places, uint hash, long first, long second)
    {
        var mask = places - 1;

        for (var place = hash & mask; ; place = (place + 1) & mask)
        {
            var page = PageOf(pages, place, out var word);

            if (page[word] == 0 && (_wordsPerPlace == 1 || page[word + 1] == 0))
            {
                page[word] = first;

                if (_wordsPerPlace == 2)
                {
                    page[word + 1] = second;
                }

                return;
            }
        }
    }

    private bool FitsTail(PartSizes size) =>
        size.Segments == 0 && _chunkCount > 0 && _chunks[_chunkCount - 1] is char[] tail && tail.Length - _used >= size.Length;

    private bool Fits(PartSizes size)
    {
        if (size.Length == 0 || FitsTail(size))
        {
            return true;
        }

        return _chunkCount < _chunks.Length && PartBuffer<char>.Fits(_chunks[_chunkCount], size);
    }

    private long PendingBytes() => _chunkCount < _chunks.Length && _chunks[_chunkCount] is { } pending
        ? PartBuffer<char>.Bytes(pending)
        : 0;

    // Twice the last, from FirstChunk up to MostChunk, and at least
    // the bound of the key that needs it. Only for a contiguous key.
    private int NextChunkLength(PartSizes size)
    {
        var length = FirstChunk;

        if (_chunkCount > 0)
        {
            var last = _chunks[_chunkCount - 1] is char[] chunk ? chunk.Length : MostChunk;
            length = last >= MostChunk / 2 ? MostChunk : 2 * last;
        }

        return Math.Max(length, checked((int)size.Length));
    }

    private void AddChunk(PartSizes size)
    {
        if (_chunkCount == _chunks.Length)
        {
            var list = new Array[NextDirectoryLength(_chunks.Length)];
            Array.Copy(_chunks, list, _chunkCount);
            _textBytes += (long)(list.Length - _chunks.Length) * IntPtr.Size;
            _chunks = list;
        }

        Array chunk = size.Segments == 0 ? new char[NextChunkLength(size)] : size.AllocateSegments<char>();
        _textBytes += PartBuffer<char>.Bytes(chunk) - PendingBytes();
        _chunks[_chunkCount] = chunk;
    }
}
