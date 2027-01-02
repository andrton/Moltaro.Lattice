using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Entities;

// The entities of one entity type in an open database: the root layout they are stored with, the
// primary index that finds them, and reads by key, through enumeration and through a secondary index.
// A read takes one written state and the position of its answer. An ordinary read copies the root.
// A protected view keeps the root in place while its callback runs. An enumeration returns once every
// entity unchanged during the pass, and a search returns every entity with its key for the whole search.
// Reads take no lock and run inside the protection of reads
// (Protection.ReadEpochs), while the write executor changes the index and the root entries under the
// lock of the writes; a read takes the state of an entry by its stamp (TakeEntry; ChangePublisher writes
// it). A write being prepared looks its key up under that lock (TryFind), outside the protection.
// docs/design/arena-protocol.md says how, in "The stamp of a root entry" and "The reads of an entity
// table"; the search is in docs/design/ordered-index.md, "The search by a full key".
//
// The stamp is adapted from crossbeam (https://github.com/crossbeam-rs/crossbeam), SeqLock of
// crossbeam-utils/src/atomic/seq_lock.rs and the optimistic read of AtomicCell (atomic_load of
// crossbeam-utils/src/atomic/atomic_cell.rs), at commit a28f40fdddb70bea8e5faf0efad9af0be4b9dbea, under
// MIT, which the project offers beside Apache-2.0, Copyright (c) 2019 The Crossbeam Project Developers
// (THIRD-PARTY-NOTICES.md). The rest of the type is the engine's own.
//
// The database compiles the root and index layouts when it opens. How its keys are hashed,
// compared and read from a root is the business of its primary keys (PrimaryKeys).
internal sealed class EntityTable
{
    // The sequence of the last mutation of a root entry while a write changes its root or its state,
    // the mark of the stamp: no published write has it, the first has 1 (docs/design/arena-protocol.md,
    // "The stamp of a root entry").
    public const ulong MutationInProgress = 0;

    // The words of the index a round of a step of an enumeration walks at most inside the protection of
    // reads (arena-protocol.md, "An enumeration"). Measured in Release, two runs each on a loaded
    // machine, on 1,000,000 entities with an Int64 or a String key: a pass returned all but 10 of them,
    // the index grew, and the keys inserted for the growth were deleted again, so that the 10 steps left
    // walked the whole grown table, nearly every word an entry to skip, at 0.5 to 1 microsecond an
    // entry. In one round each, as before this bound, the longest step stayed inside the protection 117
    // to 269 ms. In rounds of 256 words the longest round stayed inside 0.14 to 2.6 ms, of 1,024 words
    // 1.9 to 3.6 ms and of 4,096 words 2.5 to 7.9 ms; an ordinary round of 256 such words takes some
    // tens of microseconds, and the longest are rounds the machine interrupted. The 10 steps took 0.2 to
    // 0.9 s together in rounds of 256 words and 0.4 to 1.0 s in one round each: leaving the protection
    // and entering it again, some tens of nanoseconds, is lost in that. A round over empty words takes
    // about a microsecond. A step that finds an entity among the first words, as every step does while
    // the index does not grow, takes one round.
    public const int WordsPerRound = 256;

    // The entries of the index a round of a step of a search walks at most inside the protection of
    // reads, the matches it skips by Offset and the hints it passes over included, so that no round holds
    // back what writes retire for longer than a bounded piece of work however many entries a step passes.
    // The members it looks at count with them (SecondaryIndex.MembersOfAnEntry).
    // 64, 256 and 1,024 were measured on a rented ARM64 machine of 16 cores, by the walk lines of
    // index-search: no difference outside the spread of two builds of one commit, and 64 about 3 % lower at
    // Offset 10,000; a larger round holds retired memory longer for nothing shown.
    public const int EntriesPerRound = 256;

    // This, the next one, the clock, the primary index and the views are null once the load has ended (LetGo).
    private Arena _arena;

    private RootTable _roots;

    private readonly ReadEpochs _epochs;

    private PositionClock _clock;

    private PrimaryIndex _index;

    // The primary keys of the entity type: their kind, their hash in the index, their equality, the key a
    // root stores and their form in the replication stream. Held by value, so that its fields lie in the
    // table and a read by key loads them as the table's own; every caller uses it where it lies, without a
    // copy (PrimaryKeys).
    public readonly PrimaryKeys Keys;

    private EntityTable(
        LatticeEntityType entityType,
        RootLayout layout,
        PrimaryKeys keys,
        Arena arena,
        RootTable roots,
        ReadEpochs epochs,
        RetiredMemory retired,
        PositionClock clock,
        ResidentViews views,
        DatabaseLayout? prepared)
    {
        EntityType = entityType;
        Layout = layout;
        Keys = keys;
        _arena = arena;
        _roots = roots;
        _epochs = epochs;
        _clock = clock;
        _index = new PrimaryIndex(retired);
        _indexes = [.. entityType.Indexes.OrderBy(index => index.CollectionPart is not null).Select(index => SecondaryIndex.Open(index, layout, arena, retired, prepared?[index]))];
        HasUniqueIndex = _indexes.Any(index => index.IsUnique);
        _views = views;

        var plain = entityType.Indexes.Count(index => index.CollectionPart is null);

        _plainIndexes = plain == _indexes.Length ? _indexes : _indexes[..plain];
    }

    public LatticeEntityType EntityType { get; }

    public RootLayout Layout { get; }

    // The secondary indexes of the entity type: those over its fields in the order the schema declares them, then
    // those over the members of a collection, in the same order. Declared after the properties above, because
    // the runtime lays out the references of a class in the order of their declaration: so the three arrays and
    // views from here on, which a read by key never loads, lie after the references it loads, Layout among them,
    // which keep their offsets in the table (JIT listing at full optimization). Only Keys, held by value and so
    // after every reference, moves by the 8 bytes of each one added.
    private readonly SecondaryIndex[] _indexes;

    // What a protected view reads a root through, one for all the tables. A read by key never loads it, so it
    // lies after _indexes.
    private ResidentViews _views;

    // The first part of _indexes, and the same array when no index goes through a collection, so that an index over
    // fields has one place in both.
    private readonly SecondaryIndex[] _plainIndexes;

    // What the primary index holds, in bytes, and what it is building while it grows. For the publishing
    // thread and the counters.
    public long IndexBytes => _index.Bytes;

    public long ReplacementIndexBytes => _index.ReplacementBytes;

    // The secondary indexes of the entity type, each kept with the data (Indexes.SecondaryIndex): those over its fields
    // first, then those over the members of a collection. A place is one of these wherever it is used.
    public ReadOnlySpan<SecondaryIndex> Indexes => _indexes;

    // Those over the fields, one entry for each entity; each stands at its place in Indexes.
    public ReadOnlySpan<SecondaryIndex> PlainIndexes => _plainIndexes;

    // Those over the members of a collection, an entry for each different key of an entity.
    public ReadOnlySpan<SecondaryIndex> MemberIndexes => _indexes.AsSpan(_plainIndexes.Length);

    // Whether one of the secondary indexes is unique, so that a write that sets a value of it is checked
    // (Entities.ChangePublisher.TryReserve).
    public bool HasUniqueIndex { get; }

    // Where the secondary index of the given declaration of this entity type stands in Indexes, the same in the table of
    // every load.
    public int PlaceOf(LatticeIndex definition)
    {
        for (var place = 0; place < _indexes.Length; place++)
        {
            if (ReferenceEquals(_indexes[place].Definition, definition))
            {
                return place;
            }
        }

        throw new UnreachableException($"Index {definition.Name} does not belong to {EntityType.Name}.");
    }

    // Once the load has ended, when no read is inside and none enters any more: lets go of the data, which a set holds
    // through this table until it has the next one, and a search that an application has begun for as long as it is kept
    // (SecondaryIndex.LetGo). The clock goes too, since it leads to that of every load the child tries after this one. What
    // says how the entities are laid out stays.
    public void LetGo()
    {
        _arena = null!;
        _roots = null!;
        _clock = null!;
        _index = null!;
        _views = null!;

        foreach (var index in _indexes)
        {
            index.LetGo();
        }
    }

    // The live entities of the type: the entries of its primary index. Under the lock of the writes,
    // which a master takes to register a child (Children.Capture).
    public int Count => _index.Count;

    // For the loader of a child, before the first root of the type is placed: sizes the primary index
    // for the count of roots the master announced (Indexes.PrimaryIndex.Presize). Under the lock of the
    // writes.
    public void Presize(long count) => _index.Presize(count);

    // Adds the arrays of the primary index and of each secondary index, for the inspection of the tests
    // (EngineDatabase.InspectHeld).
    public void ReportHeld(List<HeldArray> held)
    {
        _index.ReportHeld(held);
        foreach (var index in _indexes)
        {
            index.ReportHeld(held);
        }
    }

    // What sizing the primary index for count entries charges, 0 when it is that size already.
    public long PresizeCapacity(long count) => _index.PresizeCapacity(count);

    // The table of an entity type of the schema, when the database opens, whose primary index hashes
    // with the seed of the instance. Compile root and secondary index layouts here unless already
    // prepared for a persistent catalog. An entity type whose fixed part does not fit one block, or one
    // that declares an index whose widest entries do not fit a node, fails the open with the
    // LatticeException, InvalidSchema, of RootLayout.Compile or Ordered.IndexLayout.Compile.
    public static EntityTable Open(
        LatticeEntityType entityType,
        LatticeSchema schema,
        Arena arena,
        RootTable roots,
        ReadEpochs epochs,
        RetiredMemory retired,
        PositionClock clock,
        ResidentViews views,
        ulong seed,
        DatabaseLayout? prepared = null)
    {
        var layout = prepared?[entityType] ?? RootLayout.Compile(entityType, schema);
        var keys = new PrimaryKeys(entityType, schema.StringEncoding, seed);

        return new EntityTable(entityType, layout, keys, arena, roots, epochs, retired, clock, views, prepared);
    }

    // For a write being prepared, under the lock of the writes, whose holder is the only thread that
    // changes the index and the root entries, so it reads them without the protection of reads: finds a
    // key of an entity type the engine stores, with the handle of the lifetime of its root and the root
    // its entry holds. No other write of that key is prepared and unpublished meanwhile
    // (Writes.WriteCoordinator), so what it finds stays the state of its key until the write is published
    // or withdrawn.
    public bool TryFind(in EntityKey key, out RootHandle handle, out ArenaAddress root)
    {
        if (TryFindSlot(key, Keys.HashOf(key), out var slot))
        {
            ref var entry = ref _roots.EntryOfSlot(slot);

            handle = new RootHandle(entry.Generation, slot);
            root = entry.Root;

            return true;
        }

        handle = default;
        root = default;

        return false;
    }

    // Makes room in the index for one more key before an insert is published, beside the inserts
    // prepared before it and not published yet, so that no publication allocates; the index grows
    // while reads go on (Indexes.PrimaryIndex). Under the lock of the writes.
    public void Reserve(in EntityKey key) => _index.Reserve(Keys.HashOf(key));

    // Gives back the room an insert reserved, when it is withdrawn. Under the lock of the writes.
    public void ReleaseReservation() => _index.Release();

    // Maps an absent key to the root entry of its new root, after Reserve.
    public void Add(in EntityKey key, RootHandle handle) => _index.Add(Keys.HashOf(key), handle.Slot);

    // Removes the key of the root entry from the index.
    public void Remove(in EntityKey key, RootHandle handle) => _index.Remove(Keys.HashOf(key), handle.Slot);

    // Arms the switch of the tests on the primary index of an entity type the engine stores
    // (EngineDatabase.ArmGrowthSwitch).
    public void ArmGrowthSwitch(Action action) => _index.ArmGrowthSwitch(action);

    // For a replace of a stored entity, and an upsert that replaces one: makes the key among the values
    // the key as it is stored. The primary key is immutable (decision on mutation commands, "Immutable
    // primary keys"), so a write through another spelling of a String key compared without case keeps
    // the spelling the entity was created with, and replaces every other field. A key of any other type
    // is the stored key exactly, as is a String key compared with Ordinal. The values are those the core
    // took for this write alone (EntityBinding.ValuesForWrite, LatticeRecord.ValuesForWrite): the array
    // is the write's own, so nothing of the caller's is changed. A write being prepared calls it under
    // the lock of the writes, as it looks its key up (TryFind), and the root it reads stays the current
    // one until the write is published or withdrawn.
    public void KeepStoredKey(RootHandle handle, object?[] values)
    {
        var fields = EntityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (field.Declaration.TextComparison is not { IgnoresCase: true })
            {
                continue;
            }

            var stored = new RootReader(_arena, Layout, _roots.Entry(handle).Root);
            if (!ValueComparer.SameText(stored.ReadText(field), (string)values[field.Ordinal]!))
            {
                values[field.Ordinal] = stored.GetString(field);
            }
        }
    }

    // Only the two checked shapes of a primary key reach the protected lookup. Specializing the same
    // algorithm keeps a scalar lookup small and a composite key in the caller's storage.
    private uint LookupHash<TLookup>(in TLookup key)
        where TLookup : struct, allows ref struct
    {
        if (typeof(TLookup) == typeof(PrimaryKey))
        {
            return Keys.HashOf(Unsafe.As<TLookup, PrimaryKey>(ref Unsafe.AsRef(in key)));
        }

        if (typeof(TLookup) == typeof(EntityKey))
        {
            return Keys.HashOf(Unsafe.As<TLookup, EntityKey>(ref Unsafe.AsRef(in key)));
        }

        throw new UnreachableException();
    }

    // Reads the entity with the key into the copy, when it exists, with the revision of the
    // state copied. One lookup of a primary key is enough: an insert publishes its entry before
    // the position (arena-protocol.md, "What a read sees"), so a read that begins once its node has
    // reached a position finds every entity inserted up to it. ObjectDisposedException after the close.
    public ReadOutcomeEnum TryRead<TLookup, TCopy, TResult>(in TLookup key, ref TCopy copy, out LatticeRevision revision)
        where TLookup : struct, allows ref struct
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        // The full key of a unique index has no hash: the tree of its index finds it.
        var hash = typeof(TLookup) == typeof(UniqueKey) ? 0 : LookupHash(key);
        var protection = _epochs.TryEnter();

        if (protection == ReadEpochs.Refused)
        {
            revision = default;

            return OutcomeOfRefusal();
        }

        try
        {
            if (typeof(TLookup) == typeof(UniqueKey))
            {
                return TryCopyOwner<TCopy, TResult>(Unsafe.As<TLookup, UniqueKey>(ref Unsafe.AsRef(in key)), ref copy, out revision) ? ReadOutcomeEnum.Found : ReadOutcomeEnum.NotFound;
            }

            if (!TryFindSlot(key, hash, out var slot))
            {
                revision = default;

                return ReadOutcomeEnum.NotFound;
            }

            ref var entry = ref _roots.EntryOfSlot(slot);

            // The switch of the tests, after the read found its root and before it copies it.
            _epochs.OfferReadSwitch(new RootHandle(entry.Generation, slot));

            return TryCopy<TCopy, TResult>(ref entry, ref copy, out revision, CancellationToken.None) ? ReadOutcomeEnum.Found : ReadOutcomeEnum.NotFound;
        }
        finally
        {
            _epochs.Exit(protection);
        }
    }

    // Of a read of one entity that the protection refused: the end of the instance is thrown, that of the load returned.
    private ReadOutcomeEnum OutcomeOfRefusal()
    {
        _epochs.Lifecycle.Read().ThrowIfEnded();

        return ReadOutcomeEnum.LoadEnded;
    }

    // Before the first binding of a typed view, which does not hold an epoch. The lookup
    // still checks this same state when it enters the protection of reads.
    public void CheckViewAvailability() => _epochs.Lifecycle.Read().ThrowIfEnded();

    // Takes one stamped root under its own epoch and holds that epoch while the viewer runs. The result is that of the
    // viewer when the entity was found.
    public ReadOutcomeEnum TryView<TLookup, TState, TResult>(in TLookup key, TState input,
        LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, out TResult? result)
        where TLookup : struct, allows ref struct
    {
        var hash = typeof(TLookup) == typeof(UniqueKey) ? 0 : LookupHash(key);
        var protection = _epochs.TryEnterView();
        Exception failure;

        if (protection == ReadEpochs.Refused)
        {
            result = default;

            return OutcomeOfRefusal();
        }

        try
        {
            ArenaAddress root;
            RevisionParts state;

            if (typeof(TLookup) == typeof(UniqueKey))
            {
                if (!TryTakeOwner(Unsafe.As<TLookup, UniqueKey>(ref Unsafe.AsRef(in key)), out root, out state))
                {
                    result = default;
                    return ReadOutcomeEnum.NotFound;
                }
            }
            else
            {
                // One lookup, as a read by key: a miss is the answer (arena-protocol.md, "What a read sees"). The
                // switch of the tests comes after the lookup that missed.
                if (!TryFindSlot(key, hash, out var slot))
                {
                    _epochs.OfferReadSwitch(default);
                    result = default;
                    return ReadOutcomeEnum.NotFound;
                }

                ref var entry = ref _roots.EntryOfSlot(slot);
                _epochs.OfferReadSwitch(new RootHandle(entry.Generation, slot));
                var stamp = TakeEntry(ref entry, _epochs, _clock, CancellationToken.None, out var rootState, out root, out var memberMark, out _);
                if (rootState != RootStateEnum.Live)
                {
                    result = default;
                    return ReadOutcomeEnum.NotFound;
                }

                state = new RevisionParts(_clock.History, stamp, memberMark);
            }

            var view = _views.Root(Layout, root, state);
            try
            {
                result = viewer(view, input);
                return ReadOutcomeEnum.Found;
            }
            catch (Exception exception)
            {
                // Caller filters run before finally. Catch here so that the epoch is
                // released before the original callback failure reaches a caller filter.
                failure = exception;
            }
        }
        finally
        {
            _epochs.Exit(protection);
        }

        ExceptionDispatchInfo.Throw(failure);
        throw new UnreachableException();
    }

    // A new enumeration of the entity type under the read limits of the options, standing before its
    // first step, with the highest number given to a lifetime so far as its mark. It begins outside the protection of
    // reads, so its load can have ended: the first step of the pass is then refused, whatever its mark is.
    public EntityPass StartPass(ReadSettings settings) =>
        new(EntityType.Name, _epochs, new ReturnedKeys(Keys), settings, _roots?.LastNumber ?? 0);

    // Reads the next entity of the enumeration into the copy and stages it in the pass, as
    // docs/design/arena-protocol.md, "An enumeration", says: true when there is one, which the caller
    // builds and then commits to the pass; false at the end. Each round enters the protection of reads and leaves
    // it, and a call holds nothing when it returns; a pass whose entity was not committed, because its
    // build failed, finds it again at its next step. ObjectDisposedException after the close, at every
    // call, and LatticeException with Unavailable once the load the pass began in has ended;
    // LatticeException with ReadLimitExceeded from a call that would exceed a read limit and from
    // every call after it (EntityPass). The token of an asynchronous enumeration ends the wait of a
    // round for a slot of the protection, and every look at a limit looks at it first (ReadLimits), so a
    // cancellation is reported before a limit is and takes effect between two rounds;
    // OperationCanceledException then, with the pass as it was before the call.
    public bool TryReadNext<TCopy, TResult>(EntityPass pass, ref TCopy copy, CancellationToken cancellationToken = default)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        // The time of the step begins before the protection, whose slot it may wait for.
        var started = pass.StartStep();

        try
        {
            var position = pass.Position;
            var version = pass.Version;

            while (true)
            {
                PartSizes? room = null;

                // This table was taken before the protection of the pass admits the round, so both are of one load.
                var protection = pass.Epochs.Enter(cancellationToken);

                try
                {
                    pass.CheckRound(started, cancellationToken);

                    var table = _index.TableAndVersion(out var current);

                    // Step 1 of a round (arena-protocol.md, "An enumeration"): a grown table is walked
                    // from its start.
                    if (current != version)
                    {
                        position = 0;
                        version = current;
                    }

                    var stop = position + WordsPerRound;

                    while (table.TryFindNext(ref position, stop, out var slot, out var hash))
                    {
                        ref var entry = ref _roots.EntryOfSlot(slot);

                        // Step 2 of a round (arena-protocol.md, "An enumeration"): a lifetime numbered above the
                        // mark was inserted after the pass began. Its number is stored before the release store of
                        // the word that names its slot, which TryFindNext loaded with acquire semantics: by Add,
                        // or by Journal.Encode over the 0 Add left, both under the lock the publication takes
                        // after them. A published entry is never numbered 0, and 0 is never skipped.
                        if (entry.StoredRootId > pass.Mark)
                        {
                            continue;
                        }

                        // Any root of the entry holds the key of its lifetime (arena-protocol.md, "A
                        // read by key"); it is live or retired, never freed, while the round is inside.
                        var stored = new RootReader(_arena, Layout, entry.AcquireRoot());

                        if (pass.Returned.Contains(hash, stored))
                        {
                            continue;
                        }

                        // Step 3 of a round (arena-protocol.md, "An enumeration"): without room for its
                        // key, the round ends before the entry and before it copies anything; the next
                        // round reads the entry again once the room is made.
                        if (!pass.Returned.HasRoomFor(stored, out var bound))
                        {
                            position--;
                            room = bound;

                            break;
                        }

                        if (!TryCopy<TCopy, TResult>(ref entry, ref copy, out _, cancellationToken))
                        {
                            continue;
                        }

                        pass.Returned.Stage(hash, stored, bound);
                        pass.Stage(position, version);

                        return true;
                    }

                    // Step 4 of a round (arena-protocol.md, "An enumeration"): a round that walked to the end of
                    // the table, stopped neither at its bound nor for room, ends the pass, whatever was published.
                    // The switch of the tests comes before it ends.
                    if (room is null && position < stop)
                    {
                        _epochs.OfferReadSwitch(default);

                        return false;
                    }
                }
                finally
                {
                    pass.Epochs.Exit(protection);
                }

                // Outside the protection: the room is counted against the memory limit, whose check looks at
                // the token first, then made.
                if (room is { } size)
                {
                    if (pass.LimitsMemory)
                    {
                        pass.CheckMemory(pass.Returned.BytesWithRoomFor(size), cancellationToken);
                    }

                    pass.Returned.MakeRoom(size);
                }
            }
        }
        finally
        {
            pass.EndStep(started);
        }
    }

    // One step of a search through the index, from where the search stands (IndexSearch), as the key and
    // the search say: by the leading parts of the key and a range on the next, in the index order or its
    // exact reverse, passing over the matches its Offset still skips. True when there is an entity, copied
    // into the copy, with the place past it, which the caller takes once it has built the entity, and what
    // only a walk needs staged, which it commits then (IndexSearch.Commit); a build that fails takes neither,
    // so the next step reads that entity again (SetOperations.Next). False at the end.
    // ObjectDisposedException after the close, LatticeException with Unavailable once the load of the index has
    // ended, whichever load this table belongs to, and with ReadLimitExceeded from a
    // step that would exceed a read limit and from every step after it (ReadLimits). The token ends the wait
    // of a round for a slot of the protection, and every look at a limit looks at it first (ReadLimits), so
    // a cancellation is reported before a limit is; OperationCanceledException then. Allocates nothing but
    // what the copy makes and what WalkProgress holds, which room made outside the protection grows.
    //
    // docs/design/ordered-index.md, "How a range is walked", says what a step does and why it returns an
    // entity at most once, every entity that keeps its key, and its entities in the order of the walk.
    public bool TrySearch<TCopy, TResult>(SecondaryIndex index, in IndexKey key, ref IndexSearch search, ref TCopy copy, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class =>
        search.EndsAt != 0
            ? StepWithoutWalk(index, ref search, out sequence, out next, cancellationToken)
            : StepThrough<TCopy, TResult>(index, key, ref search, ref copy, copies: true, out sequence, out next, cancellationToken);

    // For Find with options, once it has returned its Limit: whether a match follows where the search stands, by a
    // step that copies nothing and moves nothing; false without a descent when a step saw the end of the
    // search. For a count, which gives the search an Offset that no number of matches uses up (Sets.SearchByKeys.Count).
    public bool SearchHasMore(SecondaryIndex index, in IndexKey key, ref IndexSearch search, CancellationToken cancellationToken)
    {
        if (search.EndsAt != 0)
        {
            return StepWithoutWalk(index, ref search, out _, out _, cancellationToken);
        }

        var none = default(NoCopy);

        return StepThrough<NoCopy, object>(index, key, ref search, ref none, copies: false, out _, out _, cancellationToken);
    }

    // The same for a search with conditions, of which there may be none.
    public bool SearchHasMore(SecondaryIndex index, in IndexKey key, ref IndexSearch search, SearchCondition[] conditions, CancellationToken cancellationToken)
    {
        if (search.EndsAt != 0)
        {
            return StepWithoutWalk(index, ref search, out _, out _, cancellationToken);
        }

        var none = new MatchingCopy<NoCopy, object>(default, conditions);

        return StepThrough<MatchingCopy<NoCopy, object>, object>(index, key, ref search, ref none, copies: false, out _, out _, cancellationToken);
    }

    // The step of a search by the kind of its index. Inlined: for an index over fields it is the test and the step.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool StepThrough<TCopy, TResult>(SecondaryIndex index, in IndexKey key, ref IndexSearch search, ref TCopy copy, bool copies, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class =>
        index.IsOverMembers
            ? StepThroughMembers<TCopy, TResult>(index, key, ref search, ref copy, copies, out sequence, out next, cancellationToken)
            : Step<TCopy, TResult>(index, key, ref search, ref copy, copies, out sequence, out next, cancellationToken);

    // The step compiled for an index over members (IOverMembers). What the copy made and rented goes back to the caller's,
    // also when the step fails.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool StepThroughMembers<TCopy, TResult>(SecondaryIndex index, in IndexKey key, ref IndexSearch search, ref TCopy copy, bool copies, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var ofMembers = new MemberCopy<TCopy, TResult>(copy);

        try
        {
            return Step<MemberCopy<TCopy, TResult>, TResult>(index, key, ref search, ref ofMembers, copies, out sequence, out next, cancellationToken);
        }
        finally
        {
            copy = ofMembers.Copied;
        }
    }

    // A step of a search that has nothing to walk: one whose step before saw its end, which ends at the
    // sequence of that step. Kept apart from Step, whose frame holds the walk and the scratch of its
    // keys, which such a step needs neither of. It reads nothing of the arena, so it takes no slot of the
    // protection of reads; it looks at what the protection refuses by, so that a step after the close, the
    // fault or the end of the load is refused as every step is and the search lets go of what it remembers, and
    // it looks at the limits as every round does.
    private bool StepWithoutWalk(SecondaryIndex index, ref IndexSearch search, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
    {
        next = search.Place;

        // The time of the step begins before the protection, whose slot it may wait for.
        var started = search.Limits.StartStep();

        try
        {
            var epochs = index.Epochs;
            var state = epochs.Lifecycle.Read();

            if (state.RefusesReads || epochs.HasEnded)
            {
                search.RefuseForState(state);
            }

            search.CheckRound(started, cancellationToken, EntityType.Name, index.Definition.Name);
            sequence = search.EndsAt;

            return false;
        }
        finally
        {
            search.Limits.EndStep(started);
        }
    }

    // Enters the protection of the reads of the load the index belongs to, for a round of a step of the search. After the
    // close, once the database is faulted and once that load has ended, every step fails here, so the search is over for
    // good and lets go of what it remembers, as when a read limit fails it.
    private static int EnterProtection(SecondaryIndex index, ref IndexSearch search, CancellationToken cancellationToken)
    {
        var protection = index.Epochs.TryEnter(cancellationToken);

        if (protection == ReadEpochs.Refused)
        {
            search.RefuseForState(index.Epochs.Lifecycle.Read());
        }

        return protection;
    }

    // A step of a search (TrySearch), or a look at whether a match follows when it copies nothing
    // (SearchHasMore), through an index, of a search whose end no step has seen. Each round enters the
    // protection of reads, walks at most EntriesPerRound entries of the index (IndexWalk) and leaves it. A
    // round ends before an entry when what the step needs to go on is not there: a WalkProgress, room for a
    // key to remember or for an entry to stand at or after; it then stands at that entry, when it can write
    // it, and the room is counted against the memory limit and made outside the protection, and the next
    // round reads the entry anew. A round that cannot write where it stands goes on from where the search
    // stood before it, and the next round walks again over what this one passed. That is correct only because
    // of the remembered set: every match this round skipped by Offset it remembered at once, so the next
    // round passes over it by its key and does not count it against Offset again, and the entities returned
    // before are passed over the same way.
    //
    // The scratch of the search keys is not zeroed: a key writes every byte the order reads of it. A full key
    // takes one search key and one scratch of SearchKey.ScratchBytes, any other key two. The walk of a round
    // is made in one place of the frame, which every round writes anew: the frame of a step is zeroed at
    // every call for the references in it, so each place in it costs every step.
    [SkipLocalsInit]
    private bool Step<TCopy, TResult>(SecondaryIndex index, in IndexKey key, ref IndexSearch search, ref TCopy copy, bool copies, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var full = search.FullKey;
        Span<byte> scratch = stackalloc byte[full ? SearchKey.ScratchBytes : 2 * SearchKey.ScratchBytes];
        var entityName = EntityType.Name;
        var indexName = index.Definition.Name;

        // The key of the first entity of a lazy search by a full key, which the step keeps instead of making
        // the set of the walk (FirstKey): taken inside the protection, stored once the step has left it.
        var keepsFirst = false;
        var firstHash = 0u;
        var firstWords = (First: 0L, Second: 0L);

        // Of a search over members, the state its conditions rejected last, which they reject at the entries that follow too.
        // Without it, and with the members looked at before the conditions, 13 searches that rejected an entity of 20,000
        // members took two and a half minutes, and with 4,000 members 6 s (Release, a CI runner).
        var rejected = default(RootHandle);
        var rejectedStamp = MutationInProgress;

        sequence = 0;
        next = search.Place;

        // The time of the step begins before the protection, whose slot it may wait for.
        var started = search.Limits.StartStep();

        try
        {
            // The second step of a search that kept the key of its first entity makes the set of the walk
            // now, outside the protection, and begins it with that key.
            if (search.First is { } first)
            {
                BeginSet(ref search, first, cancellationToken, entityName, indexName);
            }

            while (true)
            {
                // The room this round needs, to be made after leaving
                // protection. A fixed scalar key needs a place even
                // though its chunk size is zero.
                PartSizes? keySize = null;
                PartSizes entrySize = default;

                var walked = full ? null : search.Progress;
                var after = walked is null ? default : walked.Last;
                var segments = walked is null ? default : walked.LastSegments;
                var walk = new IndexWalk(index, key, full, search.Reverse, search.From, after, scratch, segments);

                // As in a pass: this table was taken before.
                var protection = EnterProtection(index, ref search, cancellationToken);

                try
                {
                    search.CheckRound(started, cancellationToken, entityName, indexName);

                    var passed = 0;
                    var exhausted = true;

                    while (walk.TryNext(out var entry, out var ends))
                    {
                        var identity = IndexLayout.IdentityOf(entry);

                        // The bound of the work of a round: the next round goes on at this entry.
                        if (++passed > EntriesPerRound)
                        {
                            entrySize = StandAt(index, entry, identity, full, ref search);
                            exhausted = false;

                            break;
                        }

                        // The switch of the tests, at each root the step takes, before it reads it.
                        _epochs.OfferReadSwitch(identity);

                        // The entry is a hint: its root entry is not released while the step is inside,
                        // since the entries of a delete leave the tree before the entry is retired. Every
                        // entry the step meets is taken by its stamp, whatever its state, as a read takes it:
                        // the entry of an insert whose root is not installed yet as well, whose stamp is the
                        // mark until it is, so the take waits for the position of its publication. The step
                        // goes on from there: an entity it passed in its state before the publication stays
                        // passed, so a step, as separate reads may, can hold some entities of a publication
                        // as they were before it and others as after
                        // (docs/design/ordered-index.md, "How a range is walked").
                        ref var rootEntry = ref _roots.EntryOfSlot(identity.Slot);
                        var stamp = TakeEntry(ref rootEntry, _epochs, _clock, cancellationToken, out var state, out var root, out var memberMark, out var at);

                        if (state != RootStateEnum.Live)
                        {
                            continue;
                        }

                        var reader = new RootReader(_arena, Layout, root);

                        // The walk meets an entity at each of its members the search finds. One just rejected and not written
                        // since, or returned before, is passed over without a look at its members.
                        if (default(TCopy) is IOverMembers)
                        {
                            if (stamp == rejectedStamp && identity == rejected)
                            {
                                continue;
                            }

                            if (search.Progress is { } met && met.Returned.Contains(Keys.StoredHash(reader), reader))
                            {
                                continue;
                            }
                        }
                        else if (!(full ? index.HasKey(reader, walk.Key) : index.HasKeyOf(reader, entry)))
                        {
                            continue;
                        }

                        // The conditions of a search that has any, on the state that would be copied. An entity they reject is as
                        // one without the key: not counted by Offset and not remembered. The type is asked first, which the JIT
                        // answers and drops: a call of the copy of a class is not inlined, since all classes share its code (JIT
                        // listing of Step over ClassCopy: no byte more than without the test, 274 more when every copy is asked).
                        if (default(TCopy) is IHasConditions && !copy.Accepts(reader, identity, ref passed))
                        {
                            if (default(TCopy) is IOverMembers)
                            {
                                rejected = identity;
                                rejectedStamp = stamp;
                            }

                            continue;
                        }

                        // After the conditions: the members can be many, and an entity rejected is met at each of them.
                        if (default(TCopy) is IOverMembers && !index.HasMemberWithKeyOf(reader, entry, ref passed))
                        {
                            continue;
                        }

                        // A match. One the walk returned or passed over before is passed over again.
                        var progress = search.Progress;
                        var hash = progress is null ? 0 : Keys.StoredHash(reader);

                        if (default(TCopy) is not IOverMembers && progress is not null && progress.Returned.Contains(hash, reader))
                        {
                            continue;
                        }

                        var skips = search.Offset > 0;

                        if (!copies && !skips)
                        {
                            sequence = at;
                            next = search.Place;

                            return true;
                        }

                        // What the walk needs from here: a WalkProgress, unless the step returns the one
                        // entity of an answer whose end it sees, or the first entity of a lazy search by a
                        // full key of an integer or Guid key, which keeps only that key (FirstKey); room for
                        // the key; room for the entry.
                        keepsFirst = progress is null && !ends && full && !skips && copies && !search.HoldsAnswer && Keys.KeyKind is KeyKindEnum.Integer or KeyKindEnum.Guid;

                        var needsProgress = !keepsFirst && (progress is not null || skips || !ends);
                        PartSizes bound = default;
                        var position = full || skips ? default : index.Layout.DetachedSize(entry, Array.MaxLength);

                        if (needsProgress && (progress is null || !progress.Returned.HasRoomFor(reader, out bound) || !progress.HasRoomFor(position)))
                        {
                            keySize = progress is null ? Keys.ReturnedSize(reader, Array.MaxLength) : bound;
                            entrySize = StandAt(index, entry, identity, full, ref search);
                            exhausted = false;

                            break;
                        }

                        if (skips)
                        {
                            progress!.Remember(hash, reader, bound);
                            search.Offset--;

                            // The value has no other owner: another root with it took it from this one.
                            if (search.EndsAtItsEntity)
                            {
                                search.EndsAt = at;

                                return false;
                            }

                            continue;
                        }

                        // An entity of the answer Find with options holds counts against the memory limit when it is
                        // added, by everything stored for it, before it is copied; the check looks at the token
                        // first, which another thread may have cancelled while the round was inside. Nothing of
                        // it is measured without a memory limit.
                        if (progress is not null && search.HoldsAnswer && search.Limits.LimitsMemory)
                        {
                            var held = reader.EntityBytes();

                            search.CheckMemory(progress.Bytes + progress.Held + held, cancellationToken, entityName, indexName);
                            progress.StageHeld(held);
                        }

                        copy.Copy(reader, new RevisionParts(_clock.History, stamp, memberMark));

                        // The sequence the take read, at which the entity copied had the state copied
                        // (docs/design/ordered-index.md, "The search by a full key").
                        sequence = at;

                        if (progress is not null)
                        {
                            progress.StageKey(hash, reader, bound);

                            if (!full)
                            {
                                progress.StageEntry(index.Layout, _arena, entry, PlaceOf(identity, search.Reverse, after: true), position);
                            }
                        }

                        // The place past the entity, which the owner takes once it has built the entity: a
                        // search by a full key goes on after its identity, any other after the entry staged.
                        next = (full ? PlaceOf(identity, search.Reverse, after: true) : search.From, ends ? sequence : 0, null);

                        if (keepsFirst)
                        {
                            firstHash = Keys.StoredHash(reader);
                            firstWords = Keys.StoredWords(reader);
                            exhausted = false;

                            break;
                        }

                        return true;
                    }

                    // The walk has no entry left: the end, whatever the database published during the round, which met
                    // every entry present throughout it (docs/design/ordered-index.md, "How a range is walked", 7).
                    // Nothing reads the sequence of an end without an entity.
                    if (exhausted)
                    {
                        next = search.Place;

                        return false;
                    }
                }
                finally
                {
                    index.Epochs.Exit(protection);
                }

                // The first entity of a lazy search by a full key, returned with its key, which is stored now
                // that the step has left the protection, for the owner to take with the place once it has
                // built the entity.
                if (keepsFirst)
                {
                    // What the search remembers counts from the moment it remembers it, the key it keeps of its
                    // first entity included.
                    if (search.Limits.LimitsMemory)
                    {
                        search.CheckMemory(FirstKey.Bytes, cancellationToken, entityName, indexName);
                    }

                    next = (next.From, next.EndsAt, new FirstKey(firstHash, firstWords.First, firstWords.Second));

                    return true;
                }

                // Outside the protection: what the round ended for is counted against the memory limit, whose
                // check looks at the token first, then made.
                if (keySize is not null || entrySize.Length > 0)
                {
                    search.Progress ??= new WalkProgress(Keys);

                    // The round begun again has to stop where this one did. It does not when it passes over the entity rejected
                    // last, and the rooms of two entries, of which one is in segments, would replace each other for ever.
                    if (default(TCopy) is IOverMembers && search.Progress.ReplacesRoomFor(entrySize))
                    {
                        rejected = default;
                    }

                    search.MakeRoom(keySize, entrySize, cancellationToken, entityName, indexName);
                }
            }
        }
        finally
        {
            search.Limits.EndStep(started);
        }
    }

    // Outside the protection, at the second step of a search that kept the key of its first entity: makes the
    // set of the keys the walk returns, counted against the memory limit as any room a walk makes, with the key
    // kept beside it, which is live until the set holds it, and begins the set with that key.
    private void BeginSet(ref IndexSearch search, FirstKey first, CancellationToken cancellationToken, string entityName, string indexName)
    {
        var made = new WalkProgress(Keys);

        if (search.Limits.LimitsMemory)
        {
            search.CheckMemory(made.Returned.BytesWithRoomFor(0) + FirstKey.Bytes, cancellationToken, entityName, indexName);
        }

        made.Returned.MakeRoom(default);
        made.Returned.Add(first.Hash, first.First, first.Second);
        search.Progress = made;
    }

    // Where a search stands at or after the entity of the identity given, in the direction given: in the
    // index order the next step starts at an identity, after an entity at the next one; in its reverse the
    // next step stays before an identity, after an entity before it, at it before the next one.
    private static RootHandle PlaceOf(RootHandle identity, bool reverse, bool after) =>
        reverse == after ? identity : identity.Next;

    // Inside the protection, when a round ends before an entry: the search stands at it, a search by a full
    // key at its identity, any other at the entry, detached into the WalkProgress when it has room for it.
    // Without a WalkProgress or without the room the search stays where it stood, and what the round needs is
    // said to the step, which makes it outside the protection: the length of the entry it could not stand
    // at is returned, 0 when it stood. The next round then walks again over the entries this one passed,
    // which is correct because the matches it skipped by Offset are remembered: it passes over them by
    // their keys and counts none of them twice.
    private PartSizes StandAt(SecondaryIndex index, ReadOnlySpan<byte> entry, RootHandle identity, bool full, ref IndexSearch search)
    {
        if (full)
        {
            search.From = PlaceOf(identity, search.Reverse, after: false);

            return default;
        }

        var size = index.Layout.DetachedSize(entry, Array.MaxLength);
        if (search.Progress is not { } progress || !progress.HasRoomFor(size))
        {
            return size;
        }

        progress.StandAt(index.Layout, _arena, entry, PlaceOf(identity, search.Reverse, after: false), size);
        return default;
    }

    // Inside the protection: copies the entity that has the value. A call of its own, so that the read by primary key, compiled
    // from the same method, keeps the room to inline its lookup.
    private bool TryCopyOwner<TCopy, TResult>(in UniqueKey key, ref TCopy copy, out LatticeRevision revision)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        if (!TryTakeOwner(key, out var root, out var state))
        {
            revision = default;

            return false;
        }

        copy.Copy(new RootReader(_arena, Layout, root), state);
        revision = state.Revision;

        return true;
    }

    // For a read by the full key of a unique index, inside the protection: the root of the entity that has the value, with its
    // state; false when at some moment of the read no entity had the value. When a look has to be made again:
    // docs/design/ordered-index.md, "The read by the full key of a unique index".
    private bool TryTakeOwner(in UniqueKey lookup, out ArenaAddress root, out RevisionParts state)
    {
        var index = _indexes[lookup.Place];
        ref readonly var key = ref lookup.Key;

        while (true)
        {
            // Read before the descent: a publication between the two would otherwise go unseen.
            var position = _clock.Sequence;
            var walk = new OwnerWalk(index, key);
            var changedSince = false;

            while (walk.TryNext(out var identity))
            {
                // The switch of the tests, at each root the look takes, before it reads it.
                _epochs.OfferReadSwitch(identity);

                // Not released while the read is inside, as in a step of a search.
                ref var entry = ref _roots.EntryOfSlot(identity.Slot);
                var stamp = TakeEntry(ref entry, _epochs, _clock, CancellationToken.None, out var rootState, out root, out var memberMark, out _);

                if (rootState == RootStateEnum.Live && index.HasKey(new RootReader(_arena, Layout, root), key))
                {
                    state = new RevisionParts(_clock.History, stamp, memberMark);

                    return true;
                }

                changedSince |= stamp > position;
            }

            if (changedSince)
            {
                continue;
            }

            // The switch of the tests, before a look that met no owner says what that means.
            _epochs.OfferReadSwitch(default);

            if (!walk.HasCrossed || _clock.Sequence == position || IsFirstLeafAsItWas(ref walk, position))
            {
                root = default;
                state = default;

                return false;
            }
        }
    }

    // After a look that read two leaves and met no owner while the position moved: whether the first is still the same node,
    // and no root behind its entries has been stored since the position given. The node alone does not tell: the entry of a
    // coming owner enters it before the root is stored.
    private bool IsFirstLeafAsItWas(scoped ref OwnerWalk walk, ulong position)
    {
        if (!walk.TryGoBack())
        {
            return false;
        }

        while (walk.TryNext(out var identity))
        {
            if (TakeEntry(ref _roots.EntryOfSlot(identity.Slot), _epochs, _clock, CancellationToken.None, out _, out _, out _, out _) > position)
            {
                return false;
            }
        }

        return true;
    }

    // The slot of the root entry of the key: the first entry of its hash whose root stores the key.
    private bool TryFindSlot<TLookup>(in TLookup key, uint hash, out uint slot)
        where TLookup : struct, allows ref struct
    {
        var probe = _index.Find(hash);

        while (probe.Next(out slot))
        {
            if (KeyEquals(slot, key))
            {
                return true;
            }
        }

        return false;
    }

    // Whether the root of the entry in the slot stores the key, under the comparison of its field for a
    // String. The root is read once; any root the entry names while the caller is inside the protection,
    // or that the publishing thread reads, holds the key of the lifetime (arena-protocol.md, "A read by
    // key"). The comparison is written here, in the read, with what the keys give, so that the JIT inlines it
    // into a read by key at every tier: as a member of the keys of its own, tiered compilation leaves it out
    // of line, behind the read of the root it inlines first.
    private bool KeyEquals<TLookup>(uint slot, in TLookup lookup)
        where TLookup : struct, allows ref struct
    {
        var stored = new RootReader(_arena, Layout, _roots.EntryOfSlot(slot).AcquireRoot());
        if (typeof(TLookup) == typeof(PrimaryKey))
        {
            return Keys.Matches(stored, Unsafe.As<TLookup, PrimaryKey>(ref Unsafe.AsRef(in lookup)));
        }

        // LookupHash checked this shape, or the publishing thread supplied its retained key.
        Debug.Assert(typeof(TLookup) == typeof(EntityKey));
        ref readonly var key = ref Unsafe.As<TLookup, EntityKey>(ref Unsafe.AsRef(in lookup));
        var field = Keys.Field;

        return Keys.KeyKind switch
        {
            KeyKindEnum.Integer => Keys.StoredInteger(stored) == key.Integer,
            KeyKindEnum.Guid => stored.GetGuid(field) == key.Guid,
            KeyKindEnum.Composite => Keys.Matches(stored, key.Composite),
            _ => ValueComparer.TextEquals(stored.ReadText(field), field.Declaration, key.Text),
        };
    }

    // Steps 2 and 3 of a read, inside the protection: takes the state, the root and the sequence of the
    // last mutation of the entry as one state, by the stamp of the entry (arena-protocol.md, "The stamp
    // of a root entry"), and copies a live root. False for a deleted root.
    //
    // Why the triple, and the member mark read with the state, is never torn. Every load here has acquire
    // semantics and every store of the publishing thread release semantics (ChangePublisher), so a load that
    // reads what a store wrote sees everything stored before that store, by the writes before it as well,
    // which the lock of the writes orders. Suppose both loads of the stamp give S.
    // - A state, a member mark or a root older than those S was stored with: they were stored before S, and
    //   the first load read S, so the loads after it read S's or later ones.
    // - A state, a member mark or a root of a write after S's: that write stored MutationInProgress before
    //   it, and the load that read it is an acquire, so the second load of the stamp reads
    //   MutationInProgress or the stamp of a later write, never S again: every write stores a sequence
    //   greater than the entry's.
    // The sequence of the database is read between the two loads of the stamp, right after the first, and no
    // stamp above it is taken (TakeEntry; arena-protocol.md, "What a read sees"). The token of an
    // asynchronous read ends a wait for the position of a publication.
    private bool TryCopy<TCopy, TResult>(ref RootEntry entry, ref TCopy copy, out LatticeRevision revision, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var stamp = TakeEntry(ref entry, _epochs, _clock, cancellationToken, out var state, out var root, out var memberMark, out _);

        if (state != RootStateEnum.Live)
        {
            revision = default;

            return false;
        }

        var read = new RevisionParts(_clock.History, stamp, memberMark);
        copy.Copy(new RootReader(_arena, Layout, root), read);
        revision = read.Revision;

        return true;
    }

    // For the capture of a load on a master (Children.Capture), inside the protection of reads the caller
    // entered, while the master goes on writing: takes the entry as one state, by its stamp, as a read does
    // (TryCopy), and returns true with its root and the sequence of its last mutation when the root is live.
    // The caller reaches the entry by its slot in the root table, not through an index, so it meets entries
    // no read meets: a slot that was never published, that a write took for an insert and has not published
    // yet, or that a write gave back when it was refused or withdrawn, is Free or Prepared, and its stamp is
    // 0, the mark of a write in progress, which a slot given back keeps for good. Such an entry holds no live
    // root, so its state is looked at first, and the stamp is taken only of an entry that holds one.
    //
    // Why the state Live is enough to take the rest, on hardware that orders stores weakly as well. An
    // insert writes the root and the sequence of a new entry and only then stores the state Live, by a
    // store with release semantics (ChangePublisher.Install); the state is loaded here with acquire
    // semantics, so a capture that loads Live sees the root, the sequence and the type id of the lifetime
    // that store published, and the blocks of the root; it never pairs Live with the root or the sequence
    // of an earlier lifetime of the slot, a root that may have been freed. That earlier lifetime cannot be
    // seen Live either once its root may have been freed: its entry is released, and the slot given to a
    // new lifetime, only after the reads that entered before its delete was retired have left
    // (Protection.RetiredMemory), and a read that enters after that sees the delete (Protection.ReadEpochs).
    // A replace or a delete of the lifetime meanwhile is taken by the stamp, as for any read. A root found
    // live stays allocated, and its entry keeps its lifetime, until the caller leaves the protection. A
    // root of a publication whose position is not published yet is waited for, as a read waits; the token,
    // the close of the master, ends that wait.
    public static bool TryTakeLive(ref RootEntry entry, ReadEpochs epochs, PositionClock clock, CancellationToken cancellationToken, out ArenaAddress root, out ulong lastMutation, out uint memberMark)
    {
        if (entry.AcquireState() != RootStateEnum.Live)
        {
            root = default;
            lastMutation = 0;
            memberMark = 0;

            return false;
        }

        lastMutation = TakeEntry(ref entry, epochs, clock, cancellationToken, out var state, out root, out memberMark, out _);

        return state == RootStateEnum.Live;
    }

    // Step 2 of a read, inside the protection: the state, the root and the sequence of the last mutation
    // of the entry as one state, by the stamp of the entry (arena-protocol.md, "The stamp of a root
    // entry"), with the sequence of the database read right after the first load of the stamp; returns the
    // stamp. A stamp above that sequence is a publication whose position is not published yet: the read does
    // not take it, and waits as it waits at the mark, so no entity of a publication is taken in its new state
    // before its position. The root entry of an insert whose root a publication has not
    // stored yet holds the mark, as its preparation left it (Storage.Roots.RootTable.Add), so it is waited
    // for as well. The token ends the wait, with OperationCanceledException.
    private static ulong TakeEntry(ref RootEntry entry, ReadEpochs epochs, PositionClock clock, CancellationToken cancellationToken, out RootStateEnum state, out ArenaAddress root, out uint memberMark, out ulong at)
    {
        var backoff = default(SpinWait);

        while (true)
        {
            var stamp = entry.AcquireLastMutation();
            var sequence = clock.Sequence;

            at = sequence;

            if (stamp == MutationInProgress || stamp > sequence)
            {
                // The stores of a publication are made under the lock of the writes, take a few
                // nanoseconds for a write and as long as its members take for a batch, and wait for
                // nothing; its position is published once every entity is stored. The read backs off
                // until the position is. A publication that failed between its stores never publishes
                // it, and it faulted the database: the read then reports Unavailable instead of retrying.
                // Only this retry looks, at the token and then at the state of the instance, by the
                // precedence of a read inside the protection (docs/design/milestone-1-engine-contract.md,
                // "The lifecycle of an instance"): Faulted over the token; Closed is no condition, because
                // the close waits for this read and for that publication.
                var cancelled = cancellationToken.IsCancellationRequested;

                if (epochs.Lifecycle.Read().IsFaulted)
                {
                    throw InstanceLifecycle.FaultedRefusal();
                }

                if (cancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                backoff.SpinOnce();

                continue;
            }

            state = entry.AcquireState(out memberMark);
            root = entry.AcquireRoot();

            // Another stamp: a write stored between the two loads, so what they framed may be torn.
            // The next round finds the mark, while the write goes on, or its stamp.
            if (entry.AcquireLastMutation() != stamp)
            {
                continue;
            }

            return stamp;
        }
    }

    // The copy of a step that copies nothing: for a look at whether a match follows (SearchHasMore). A
    // value type, so that the step is compiled for it without virtual dispatch, as for every copy.
    private struct NoCopy : IRootCopy<object>
    {
        public readonly bool Accepts(in RootReader reader, RootHandle identity, ref int passed) => true;

        public readonly void Copy(in RootReader reader, in RevisionParts state)
        {
        }

        public readonly object Build() => throw new InvalidOperationException("A look at whether a match follows builds nothing.");

        public readonly void Return()
        {
        }
    }
}
