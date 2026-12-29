using System.Runtime.CompilerServices;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Storage.Hashing;

// Adapted from Garnet/Tsavorite (https://github.com/microsoft/garnet): the hash bucket and its
// entries of libs/storage/Tsavorite/cs/src/core/Index/Tsavorite/HashBucket.cs and HashBucketEntry.cs,
// and the walk of FindTag in TsavoriteBase.cs, at commit 3d104a76ec410499545bc7fb39d0e3168f8ee709;
// MIT licence, Copyright (c) Microsoft Corporation (see THIRD-PARTY-NOTICES.md).
//
// One table from a hash of 32 bits to slots: of a primary index (Engine.Indexes.PrimaryIndex), whose
// slots are those of root entries, and of the text table (Storage.Text.TextTable), whose slots are those
// of text entries and which only writes use: one type for both, not a second bucket table written for
// the text. A main table of buckets of one cache line, each of seven entries and a link to an overflow
// bucket (OverflowBuckets); an entry is one machine word, read and written whole, the hash of the key in
// its high half and the slot plus one in its low half, 0 for an empty word. The table holds no key and no
// reference. docs/design/milestone-1-engine-contract.md, "The hash table of the primary index", says what
// is taken from Tsavorite and what differs, and how a reader reaches each word.
//
// The capacity policy. The main table of B buckets grows by the number of entries alone: once it
// holds 4B entries (MostEntriesPerBucket), the next insert makes a table of 2B. The chains grow by
// overflow alone: an entry that finds no empty word in its bucket and the overflow buckets linked to
// it takes a new overflow bucket, and the overflow adds a page when it has none left
// (OverflowBuckets). So keys of one hash, which no larger main table separates, cost their overflow
// and no more. Beyond the largest main table (MostBucketBits) the chains take the further entries, so
// the index refuses no insert of its own.
//
// Who reads and writes. Only the thread that holds the lock of the writes changes a table, and it
// calls Reserve before the publication of every insert, so that Add finds room without allocating;
// Add checks the room all the same and refuses before it writes. A reader inside the protection of
// reads (Engine.Protection.ReadEpochs) reads the table at the same time, and every way it can reach a
// word goes through a load with acquire semantics of a store with release semantics that comes after
// what it makes reachable (the .NET memory model, not that of x64). The count of entries (Count,
// IsFull) is the publishing thread's alone; no read loads it. The text table is never read by a read, so for
// it those stores order nothing anyone needs, and it replaces a full table by a grown one without retiring
// the old one. The arrays of a table are charged as docs/design/storage-and-maintenance.md, "The memory
// budget", says (ReleaseBacking).
internal sealed class IndexTable
{
    // On average at most this many entries per main bucket (see the class, "The capacity policy"). With
    // hashes spread evenly, 4 leave about 5% of the buckets with an overflow, and an index takes 17 to 34
    // bytes an entry whatever its key type, against 28 to 56 for an Int64 key and 36 to 72 for a Guid or
    // String key in the map of Arc.Collections that the primary index used before this table.
    public const int MostEntriesPerBucket = 4;

    // The most main buckets, as a power of two: 2^27 buckets are 2^30 words, the largest array of longs
    // below Array.MaxLength, and 4 entries a bucket make 2^29 entries. Beyond, the main table no longer
    // grows and the chains take the further entries through overflow, so the index refuses no insert of
    // its own: the count of the root table of a database, below 2^31, bounds the entries first. Lookups
    // get slower as the chains lengthen.
    public const int MostBucketBits = 27;

    // The words of a bucket: seven entries, then the link.
    public const int WordsPerBucket = 8;

    public const int EntriesPerBucket = 7;

    public const int LinkWord = 7;

    // 2^64 divided by the golden ratio, odd.
    private const ulong Fibonacci = 0x9E3779B97F4A7C15;

    private const int LineBytes = 64;

    // The words of the main buckets; pinned, so that the line alignment of the first bucket holds for
    // the life of the array.
    private readonly long[] _words;

    // The index of the first word of bucket 0, on a line boundary.
    private readonly int _first;

    // 64 less the bits of the number of main buckets.
    private readonly int _shift;

    private readonly int _mainBuckets;

    private readonly OverflowBuckets _overflow;

    private readonly MemoryBudget _budget;

    // The entries the table holds, on lines of their own (IndexTableCounts).
    private IndexTableCounts _counts;

    // A table of 2^bucketBits main buckets, empty, with overflow pages of a sixteenth of them, at
    // least one bucket, of the version given. bucketBits is 1 to MostBucketBits. Its arrays are
    // charged to the budget before they are allocated, and the arrays are allocated before anything
    // else, so a refusal or an OutOfMemoryException leaves nothing behind. The table keeps its
    // charge until ReleaseBacking, when it is dropped or its retirement is freed.
    public IndexTable(int bucketBits, int version, MemoryBudget budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketBits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bucketBits, MostBucketBits);

        Version = version;
        _mainBuckets = 1 << bucketBits;
        _budget = budget;
        var length = (_mainBuckets * WordsPerBucket) + (LineBytes / sizeof(long)) - 1;
        var bytes = MemoryBudget.ArrayBytes<long>(length);
        budget.Reserve(bytes);
        try
        {
            _words = GC.AllocateArray<long>(length, pinned: true);
            _overflow = new OverflowBuckets(Math.Max(0, bucketBits - 4), budget);
        }
        catch
        {
            budget.Release(bytes);
            throw;
        }

        _first = FirstOnLine(_words);
        _shift = 64 - bucketBits;
    }

    // The bytes the budget charges for a table of 2^bucketBits main buckets when it is made: its main
    // array and the directory and first page of its overflow buckets.
    public static long LeastCapacity(int bucketBits) =>
        MemoryBudget.ArrayBytes<long>(((1 << bucketBits) * WordsPerBucket) + (LineBytes / sizeof(long)) - 1) +
        OverflowBuckets.FirstCapacity(Math.Max(0, bucketBits - 4));

    // Releases the charge of the table's arrays, once nothing can reach the table any more: it was
    // replaced before any reader saw it, or its retirement is freed.
    public void ReleaseBacking()
    {
        _budget.Release(_words);
        _overflow.ReleaseBacking();
    }

    // Adds the arrays of the table under the owner given: the index that holds it, or the retired
    // memory that holds it for its readers.
    public void ReportHeld(List<HeldArray> held, string owner)
    {
        held.Add(new HeldArray(owner, typeof(long), _words.Length));
        _overflow.ReportHeld(held, owner);
    }

    public int BucketBits => 64 - _shift;

    // Which table of its index this is: 0 for the first, and one more for each growth, since a growth
    // replaces the table (Engine.Indexes.PrimaryIndex). A position of an enumeration belongs to the table of one
    // version (Engine.Entities.EntityPass).
    public int Version { get; }

    // The entries the table holds. For the publishing thread.
    public int Count => _counts.Entries;

    // Whether the main table holds as many entries as its policy allows, counting the entries of the
    // inserts reserved and not published yet, so that the next insert makes a table of twice the main
    // buckets, unless this one is the largest. For the publishing thread.
    public bool IsFull(int reserved) => Count + reserved >= MostEntriesPerBucket * _mainBuckets;

    // The bytes of the table: its main array, with the words that align it, and its overflow.
    public long Bytes => ((long)_words.Length * sizeof(long)) + _overflow.Bytes;

    // The word of an entry.
    public static long EntryOf(uint hash, uint slot) => (long)(((ulong)hash << 32) | (slot + 1));

    // The index of the first word of a pinned array of longs that lies on a line boundary. The array
    // is pinned, so its address stays.
    public static unsafe int FirstOnLine(long[] words)
    {
        var address = (nint)Unsafe.AsPointer(ref words[0]);
        var misalignment = (int)(address & (LineBytes - 1));

        return misalignment == 0 ? 0 : (LineBytes - misalignment) / sizeof(long);
    }

    // The main bucket of a hash.
    public int BucketOf(uint hash) => (int)((hash * Fibonacci) >> _shift);

    // A word of a main bucket, with acquire semantics (see the class).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadMain(int bucket, int word) => Volatile.Read(ref _words[_first + (bucket * WordsPerBucket) + word]);

    // A word of an overflow bucket, by its address, with acquire semantics (see the class).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadOverflow(long address, int word) => _overflow.Read(address, word);

    // Makes room for an entry of the hash before the insert is published, while the given number of
    // other inserts have room reserved and are not published yet: an empty word in the chain of the
    // hash, or an overflow bucket to take, adding pages to the overflow when it has too few left. For
    // the publishing thread; an OutOfMemoryException leaves the table as it was, with any page added
    // before it.
    //
    // Why the room holds for every insert reserved, in whatever order they are published. An insert
    // takes at most one overflow bucket: its entry goes into an empty word of its chain, or into a new
    // overflow bucket. An insert alone, with no other reserved, needs none when its chain has an empty
    // word, since nothing else can take that word before it is published. Otherwise the overflow keeps
    // at least as many free buckets as inserts are reserved, this one included. A publication takes at
    // most one bucket and ends one reservation, a withdrawn insert ends one and takes none, and a delete
    // empties a word: the free buckets stay at least the reservations, so an insert that finds no empty
    // word when it is published finds a free bucket, also the one alone whose word another insert,
    // reserved after it, took. A larger table is given the room of them all before it replaces this one
    // (Engine.Indexes.PrimaryIndex.Grow).
    public void Reserve(uint hash, int others)
    {
        if (others == 0 && EmptyWordOf(hash, out _, out _))
        {
            return;
        }

        _overflow.Reserve(others + 1);
    }

    // Adds the entry of a key that the index does not hold, after Reserve. The entry is written by
    // one store with release semantics, into an empty word of the bucket of the hash or of one of its
    // overflow buckets: a reader that sees it sees what was written before it, the root entry and the
    // root among them. When those words are all taken, the entry is written into a new overflow bucket
    // first, which no reader reaches yet, and the link to that bucket is the store that publishes it.
    // InvalidOperationException, before anything is written, when Reserve did not make room.
    public void Add(uint hash, uint slot)
    {
        var entry = EntryOf(hash, slot);

        if (EmptyWordOf(hash, out var place, out var word))
        {
            Volatile.Write(ref BucketAt(place)[word], entry);
        }
        else
        {
            var overflow = _overflow.Take();

            // Published by its own store with release semantics, not by the link alone: an
            // enumeration step reaches the new bucket through Taken (TryFindNext), before or without
            // the link, and has to see the root entry and the root behind the entry it reads.
            Volatile.Write(ref _overflow.BucketAt(overflow)[0], entry);
            Volatile.Write(ref BucketAt(place)[LinkWord], overflow);
        }

        _counts.Entries++;
    }

    // Removes the entry of the slot, which the table holds under the hash, by one store of 0, in the
    // main table or in an overflow bucket. A reader that read the word before goes on with the slot it
    // read, which the protection of reads keeps from being given to another root while it is inside
    // (Engine.Protection.RetiredMemory).
    public void Remove(uint hash, uint slot)
    {
        var entry = EntryOf(hash, slot);
        long place = -BucketOf(hash);

        while (!TryRemoveFromBucket(entry, place, out place))
        {
        }
    }

    // Looks for the exact entry in one bucket of this table version. On a miss
    // the caller can yield and resume at the next bucket under the writes lock.
    public bool TryRemoveFromBucket(long entry, long place, out long next)
    {
        var bucket = BucketAt(place);
        for (var word = 0; word < EntriesPerBucket; word++)
        {
            if (bucket[word] == entry)
            {
                Volatile.Write(ref bucket[word], 0);
                _counts.Entries--;
                next = 0;
                return true;
            }
        }

        next = bucket[LinkWord];
        if (next == 0)
        {
            throw new InvalidOperationException("A write removes an entry only after it found it.");
        }

        return false;
    }

    // Copies every entry into a larger table that no reader reaches yet. For the publishing thread.
    public void CopyInto(IndexTable grown)
    {
        for (var bucket = 0; bucket < _mainBuckets; bucket++)
        {
            CopyBucket(-bucket, grown);
        }

        for (var overflow = 1L; overflow <= _overflow.Taken; overflow++)
        {
            CopyBucket(overflow, grown);
        }
    }

    // The slot of the next entry from position on and before stop, with the hash the entry holds, in
    // the order of the words of the table, and the position after it; false when there is none, with
    // the position at stop, or before it at the end of the table. A position counts the entry words of
    // the main buckets, then those of the overflow buckets given out. It reaches an overflow bucket by
    // its address up to Taken, a load with acquire semantics that pairs with the store of Take, so the
    // page that holds the bucket is in the directory it then reads; every word is read with acquire
    // semantics, pairing with the store that published it (Add), and once, so the slot and the hash
    // are those of one entry. An entry does not move within a table: one that is there throughout a
    // walk is met once, at its word, and only a growth places entries anew.
    public bool TryFindNext(ref long position, long stop, out uint slot, out uint hash)
    {
        var mainWords = (long)_mainBuckets * EntriesPerBucket;
        var end = Math.Min(stop, mainWords + (_overflow.Taken * EntriesPerBucket));

        while (position < end)
        {
            var entry = position < mainWords
                ? ReadMain((int)(position / EntriesPerBucket), (int)(position % EntriesPerBucket))
                : ReadOverflow(((position - mainWords) / EntriesPerBucket) + 1, (int)((position - mainWords) % EntriesPerBucket));

            position++;

            if (entry != 0)
            {
                slot = (uint)entry - 1;
                hash = (uint)((ulong)entry >> 32);

                return true;
            }
        }

        slot = 0;
        hash = 0;

        return false;
    }

    private void CopyBucket(long place, IndexTable grown)
    {
        var bucket = BucketAt(place);

        for (var word = 0; word < EntriesPerBucket; word++)
        {
            var entry = bucket[word];

            if (entry != 0)
            {
                grown.Place(entry);
            }
        }
    }

    // Writes an entry into this table while no reader reaches it yet, for CopyInto: into the first empty
    // word of its chain, or into a new overflow bucket, adding a page when the overflow has none left.
    // One walk of the chain, where Reserve and Add take two.
    private void Place(long entry)
    {
        if (EmptyWordOf((uint)((ulong)entry >> 32), out var place, out var word))
        {
            BucketAt(place)[word] = entry;
        }
        else
        {
            _overflow.Reserve(1);

            var overflow = _overflow.Take();

            _overflow.BucketAt(overflow)[0] = entry;
            BucketAt(place)[LinkWord] = overflow;
        }

        _counts.Entries++;
    }

    // The words of a bucket, for the publishing thread: a place of 0 or below is the main bucket of that
    // number negated, a place above 0 the address of an overflow bucket.
    private Span<long> BucketAt(long place) =>
        place <= 0 ? _words.AsSpan(_first + ((int)-place * WordsPerBucket), WordsPerBucket) : _overflow.BucketAt(place);

    // The first empty word of the bucket of the hash or of its overflow buckets; false, with the last
    // bucket of the chain, when there is none.
    private bool EmptyWordOf(uint hash, out long place, out int word)
    {
        place = -BucketOf(hash);

        while (true)
        {
            var bucket = BucketAt(place);

            for (word = 0; word < EntriesPerBucket; word++)
            {
                if (bucket[word] == 0)
                {
                    return true;
                }
            }

            var link = bucket[LinkWord];

            if (link == 0)
            {
                word = 0;

                return false;
            }

            place = link;
        }
    }
}
