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
    private const int WordsPerRound = 256;

    // The entries of the index a round of a step of a search walks at most inside the protection of
    // reads, the matches it skips by Offset and the hints it passes over included, so that no round holds
    // back what writes retire for longer than a bounded piece of work however many entries a step passes.
    // 64, 256 and 1,024 were measured on a rented ARM64 machine of 16 cores, by the walk lines of
    // index-search: no difference outside the spread of two builds of one commit, and 64 about 3 % lower at
    // Offset 10,000; a larger round holds retired memory longer for nothing shown.
    public const int EntriesPerRound = 256;

    private readonly Arena _arena;

    private readonly RootTable _roots;

    private readonly ReadEpochs _epochs;

    private readonly PositionClock _clock;

    private readonly PrimaryIndex _index;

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
        PositionClock clock)
    {
        EntityType = entityType;
        Layout = layout;
        Keys = keys;
        _arena = arena;
        _roots = roots;
        _epochs = epochs;
        _clock = clock;
        _index = new PrimaryIndex(retired);
        _indexes = [.. entityType.Indexes.Select(index => SecondaryIndex.Open(index, layout, arena, retired))];
        HasUniqueIndex = _indexes.Any(index => index.IsUnique);
    }

    public LatticeEntityType EntityType { get; }

    public RootLayout Layout { get; }

    // The secondary indexes of the entity type, in the order the schema declares them. Declared after
    // the properties above, because the runtime lays out the
    // references of a class in the order of their declaration: so this one, which a read by key never
    // loads, lies after the references it loads, Layout among them, which keep their offsets in the table
    // (JIT listing at full optimization). Keys, held by value, lies after every reference wherever it is
    // declared.
    private readonly SecondaryIndex[] _indexes;

    // What the primary index holds, in bytes, and what it is building while it grows. For the publishing
    // thread and the counters.
    public long IndexBytes => _index.Bytes;

    public long ReplacementIndexBytes => _index.ReplacementBytes;

    // The secondary indexes of the entity type, in the order the schema declares them, each kept with the
    // data (Indexes.SecondaryIndex).
    public ReadOnlySpan<SecondaryIndex> Indexes => _indexes;

    // Whether one of the secondary indexes is unique, so that a write that sets a value of it is checked
    // (Entities.ChangePublisher.TryReserve).
    public bool HasUniqueIndex { get; }

    // The secondary index of the given declaration of this entity type.
    public SecondaryIndex IndexOf(LatticeIndex definition)
    {
        foreach (var index in _indexes)
        {
            if (ReferenceEquals(index.Definition, definition))
            {
                return index;
            }
        }

        throw new UnreachableException($"Index {definition.Name} does not belong to {EntityType.Name}.");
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
    // with the seed of the instance. The root layout and the layout of each secondary index are compiled
    // here, before any data is admitted; an entity type whose fixed part does not fit one block, or one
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
        ulong seed)
    {
        var layout = RootLayout.Compile(entityType, schema);
        var keys = new PrimaryKeys(entityType, schema.StringEncoding, seed);

        return new EntityTable(entityType, layout, keys, arena, roots, epochs, retired, clock);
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

    // Only the two checked shapes reach the protected lookup. Specializing the same
    // algorithm keeps a scalar lookup small and a composite key in the caller's storage.
    private uint LookupHash<TLookup>(in TLookup key)
        where TLookup : struct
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

    // Reads the entity with the key into the copy: true when it exists, with the revision of the
    // state copied; false when it does not. The sequence is that of the answer, as the comment of the
    // class says. ObjectDisposedException after the close. The token of an asynchronous read ends its
    // wait for a slot of the protection, with OperationCanceledException (ReadEpochs.Enter).
    public bool TryRead<TLookup, TCopy, TResult>(in TLookup key, ref TCopy copy, out LatticeRevision revision, out ulong sequence, CancellationToken cancellationToken = default)
        where TLookup : struct
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var hash = LookupHash(key);
        var protection = _epochs.Enter(cancellationToken);

        try
        {
            var found = TryFindSlot(key, hash, out var slot);

            // A key it finds needs the sequence of the database once, in TryCopy. An absent key needs
            // the sequence before a lookup that ends with the sequence unchanged (arena-protocol.md,
            // "The position of an answer"), so the read looks up again between two loads of the
            // sequence; the publishing thread writes the sequence at every write, and a read that loads it
            // only when it needs it misses its line less often.
            while (!found)
            {
                var before = _clock.Sequence;

                found = TryFindSlot(key, hash, out slot);

                if (!found && _clock.Sequence == before)
                {
                    revision = default;
                    sequence = before;

                    return false;
                }
            }

            ref var entry = ref _roots.EntryOfSlot(slot);

            // The switch of the tests, after the read found its root and before it copies it.
            _epochs.OfferReadSwitch(new RootHandle(entry.Generation, slot));

            return TryCopy<TCopy, TResult>(ref entry, ref copy, out revision, out sequence, cancellationToken);
        }
        finally
        {
            _epochs.Exit(protection);
        }
    }

    // Before the first binding of a typed view, which does not hold an epoch. The lookup
    // still checks this same state when it enters the protection of reads.
    public void CheckViewAvailability() => _epochs.Lifecycle.Read().ThrowForRead();

    // Takes one stamped root under its own epoch and holds that epoch while the
    // viewer runs. The answer's sequence is the one sampled by this lookup.
    public bool TryView<TLookup, TState, TResult>(in TLookup key, ResidentViews views, TState state,
        LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result,
        out ulong sequence, CancellationToken cancellationToken)
        where TLookup : struct
    {
        var hash = LookupHash(key);
        var protection = _epochs.Enter(cancellationToken);
        Exception failure;

        try
        {
            var found = TryFindSlot(key, hash, out var slot);
            while (!found)
            {
                var before = _clock.Sequence;
                found = TryFindSlot(key, hash, out slot);
                if (found)
                {
                    break;
                }

                // For the tests: a candidate miss is confirmed only by the next clock sample.
                _epochs.OfferReadSwitch(default);
                if (_clock.Sequence == before)
                {
                    result = default;
                    sequence = before;
                    return false;
                }
            }

            ref var entry = ref _roots.EntryOfSlot(slot);
            _epochs.OfferReadSwitch(new RootHandle(entry.Generation, slot));
            var stamp = TakeEntry(ref entry, _epochs, _clock, cancellationToken, out var rootState, out var root, out var member, out sequence);
            if (rootState != RootStateEnum.Live)
            {
                result = default;
                sequence = stamp;
                return false;
            }

            var revision = RevisionOf(_clock.History, stamp, member);
            var view = views.Root(Layout, root, revision);
            try
            {
                result = viewer(view, state);
                return true;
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
    // first step.
    public EntityPass StartPass(ReadSettings settings) =>
        new(EntityType.Name, new ReturnedKeys(Keys), settings);

    // Reads the next entity of the enumeration into the copy and stages it in the pass, as
    // docs/design/arena-protocol.md, "An enumeration", says: true when there is one, which the caller
    // builds and then commits to the pass; false at the end, with the sequence under which the index
    // showed no more, taken as for an absent key. Each round enters the protection of reads and leaves
    // it, and a call holds nothing when it returns; a pass whose entity was not committed, because its
    // build failed, finds it again at its next step. ObjectDisposedException after the close, at every
    // call; LatticeException with ReadLimitExceeded from a call that would exceed a read limit and from
    // every call after it (EntityPass). The token of an asynchronous enumeration ends the wait of a
    // round for a slot of the protection, and every look at a limit looks at it first (ReadLimits), so a
    // cancellation is reported before a limit is and takes effect between two rounds;
    // OperationCanceledException then, with the pass as it was before the call.
    public bool TryReadNext<TCopy, TResult>(EntityPass pass, ref TCopy copy, out ulong sequence, CancellationToken cancellationToken = default)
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
                // The bound of the text of a key that needs room in the pass, or -1 when none does.
                var room = -1;
                var protection = _epochs.Enter(cancellationToken);

                try
                {
                    pass.CheckRound(started, cancellationToken);

                    var before = _clock.Sequence;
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

                        if (!TryCopy<TCopy, TResult>(ref entry, ref copy, out _, out sequence, cancellationToken))
                        {
                            continue;
                        }

                        pass.Returned.Stage(hash, stored, bound);
                        pass.Stage(position, version);

                        return true;
                    }

                    // The end of the table, when the round neither stopped at its bound nor for room.
                    if (room < 0 && position < stop && _clock.Sequence == before)
                    {
                        sequence = before;

                        return false;
                    }
                }
                finally
                {
                    _epochs.Exit(protection);
                }

                // Outside the protection: the room is counted against the memory limit, whose check looks at
                // the token first, then made.
                if (room >= 0)
                {
                    if (pass.LimitsMemory)
                    {
                        pass.CheckMemory(pass.Returned.BytesWithRoomFor(room), cancellationToken);
                    }

                    pass.Returned.MakeRoom(room);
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
    // so the next step reads that entity again (SetOperations.Next). False at the end, with the sequence under
    // which the index showed no more match.
    // ObjectDisposedException after the close, LatticeException with ReadLimitExceeded from a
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
            : Step<TCopy, TResult>(index, key, ref search, ref copy, copies: true, out sequence, out next, cancellationToken);

    // For FindAsync, once it has returned its Limit: whether a match follows where the search stands, by a
    // step that copies nothing and moves nothing; false without a descent when a step saw the end of the
    // search. The sequence is that of the answer, as for a step.
    public bool SearchHasMore(SecondaryIndex index, in IndexKey key, ref IndexSearch search, out ulong sequence, CancellationToken cancellationToken)
    {
        if (search.EndsAt != 0)
        {
            return StepWithoutWalk(index, ref search, out sequence, out _, cancellationToken);
        }

        var none = default(NoCopy);

        return Step<NoCopy, object>(index, key, ref search, ref none, copies: false, out sequence, out _, cancellationToken);
    }

    // A step of a search that has nothing to walk: one whose step before saw its end, which ends at the
    // sequence of that step. Kept apart from Step, whose frame holds the walk and the scratch of its
    // keys, which such a step needs neither of. It reads nothing of the arena, so it takes no slot of the
    // protection of reads; it looks at the state the protection refuses by, so that a step after the close or
    // the fault is refused as every step is and the search lets go of what it remembers, and it looks at the
    // limits as every round does.
    private bool StepWithoutWalk(SecondaryIndex index, ref IndexSearch search, out ulong sequence, out (RootHandle From, ulong EndsAt, FirstKey? First) next, CancellationToken cancellationToken)
    {
        next = search.Place;

        // The time of the step begins before the protection, whose slot it may wait for.
        var started = search.Limits.StartStep();

        try
        {
            var state = _epochs.Lifecycle.Read();

            if (state.RefusesReads)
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

    // Enters the protection of reads for a round of a step of the search. After the close, and once the
    // database is faulted, every step fails here, so the search is over for good and lets go of what it
    // remembers, as when a read limit fails it.
    private int EnterProtection(ref IndexSearch search, CancellationToken cancellationToken)
    {
        if (!_epochs.TryEnter(cancellationToken, out var protection))
        {
            // A mark, once set, stays: the word read again refuses the read as well.
            search.RefuseForState(_epochs.Lifecycle.Read());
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
                // What the round ends for, made outside the protection: room for a key whose text takes at
                // most keyBound code units, -1 for none, and room for an entry of entryLength, 0 for none;
                // a search without a WalkProgress makes one for either.
                var keyBound = -1;
                var entryLength = 0;

                // The keys of the walk are written on the stack outside the protection, once for the round.
                var after = !full && search.Progress is { } walked ? walked.Last : default;

                var walk = new IndexWalk(index, key, full, search.Reverse, search.From, after, scratch);
                var protection = EnterProtection(ref search, cancellationToken);

                try
                {
                    search.CheckRound(started, cancellationToken, entityName, indexName);

                    var before = _clock.Sequence;
                    var passed = 0;
                    var exhausted = true;

                    while (walk.TryNext(out var entry, out var ends))
                    {
                        var identity = IndexLayout.IdentityOf(entry);

                        // The bound of the work of a round: the next round goes on at this entry.
                        if (++passed > EntriesPerRound)
                        {
                            entryLength = StandAt(index, entry, identity, full, ref search);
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
                        TakeEntry(ref rootEntry, _epochs, _clock, cancellationToken, out var state, out var root, out _, out var at);

                        if (state != RootStateEnum.Live)
                        {
                            continue;
                        }

                        var reader = new RootReader(_arena, Layout, root);

                        if (!(full ? index.HasKey(reader, walk.Key) : index.HasKeyOf(reader, entry)))
                        {
                            continue;
                        }

                        // A match. One the walk returned or passed over before is passed over again.
                        var progress = search.Progress;
                        var hash = progress is null ? 0 : Keys.StoredHash(reader);

                        if (progress is not null && progress.Returned.Contains(hash, reader))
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
                        var bound = 0;
                        var length = full || skips ? 0 : index.Layout.DetachedBytes(entry);

                        if (needsProgress && (progress is null || !progress.Returned.HasRoomFor(reader, out bound) || !progress.HasRoomFor(length)))
                        {
                            keyBound = Keys.KeyKind == KeyKindEnum.Text ? Keys.TextBound(reader) : 0;
                            entryLength = StandAt(index, entry, identity, full, ref search);
                            exhausted = false;

                            break;
                        }

                        if (skips)
                        {
                            progress!.Remember(hash, reader, bound);
                            search.Offset--;

                            continue;
                        }

                        // An entity of the answer FindAsync holds counts against the memory limit when it is
                        // added, by everything stored for it, before it is copied; the check looks at the token
                        // first, which another thread may have cancelled while the round was inside. Nothing of
                        // it is measured without a memory limit.
                        if (progress is not null && search.HoldsAnswer && search.Limits.LimitsMemory)
                        {
                            var held = reader.EntityBytes();

                            search.CheckMemory(progress.Bytes + progress.Held + held, cancellationToken, entityName, indexName);
                            progress.StageHeld(held);
                        }

                        copy.Copy(reader);

                        // The sequence of the answer, as LatticeFindResult.Position states it: the node had
                        // applied everything up to it when the search looked at the index. The sequence the
                        // take read, at which the entity copied had the state copied
                        // (docs/design/ordered-index.md, "The search by a full key").
                        sequence = at;

                        if (progress is not null)
                        {
                            progress.StageKey(hash, reader, bound);

                            if (!full)
                            {
                                index.DetachAt(entry, progress.StageEntry(length), PlaceOf(identity, search.Reverse, after: true));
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

                    // The walk has no entry left: the end, when the database published nothing over it, as for
                    // an absent key; otherwise the next round walks again from where the search stands. That is a
                    // round like any other: at most EntriesPerRound entries, after the token and the time limit.
                    if (exhausted && _clock.Sequence == before)
                    {
                        sequence = before;
                        next = search.Place;

                        return false;
                    }
                }
                finally
                {
                    _epochs.Exit(protection);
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
                if (search.Progress is null && (keyBound >= 0 || entryLength > 0))
                {
                    search.Progress = new WalkProgress(Keys);
                }

                if (search.Progress is { } made && (keyBound >= 0 || !made.HasRoomFor(entryLength)))
                {
                    if (search.Limits.LimitsMemory)
                    {
                        search.CheckMemory(made.BytesWithRoomFor(keyBound, entryLength), cancellationToken, entityName, indexName);
                    }

                    made.MakeRoom(keyBound, entryLength);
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
            search.CheckMemory(made.BytesWithRoomFor(0, 0) + FirstKey.Bytes, cancellationToken, entityName, indexName);
        }

        made.MakeRoom(0, 0);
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
    private int StandAt(SecondaryIndex index, ReadOnlySpan<byte> entry, RootHandle identity, bool full, ref IndexSearch search)
    {
        if (full)
        {
            search.From = PlaceOf(identity, search.Reverse, after: false);

            return 0;
        }

        var length = index.Layout.DetachedBytes(entry);

        if (search.Progress is not { } progress || !progress.HasRoomFor(length))
        {
            return length;
        }

        index.DetachAt(entry, progress.StandAt(length), PlaceOf(identity, search.Reverse, after: false));

        return 0;
    }

    // The slot of the root entry of the key: the first entry of its hash whose root stores the key.
    private bool TryFindSlot<TLookup>(in TLookup key, uint hash, out uint slot)
        where TLookup : struct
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
        where TLookup : struct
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
    // of a root entry"), and copies a live root. False, with the sequence of its delete, for a deleted
    // root.
    //
    // Why the triple, and the member read with the state, is never torn. Every load here has acquire
    // semantics and every store of the publishing thread release semantics (ChangePublisher), so a load that
    // reads what a store wrote sees everything stored before that store, by the writes before it as well,
    // which the lock of the writes orders. Suppose both loads of the stamp give S.
    // - A state, a member or a root older than those S was stored with: they were stored before S, and
    //   the first load read S, so the loads after it read S's or later ones.
    // - A state, a member or a root of a write after S's: that write stored MutationInProgress before
    //   it, and the load that read it is an acquire, so the second load of the stamp reads
    //   MutationInProgress or the stamp of a later write, never S again: every write stores a sequence
    //   greater than the entry's.
    // The sequence of the database is read between the two loads of the stamp, right after the first, for the
    // position of the answer (arena-protocol.md, "The position of an answer"), and no stamp above it is
    // taken (TakeEntry). The token of an asynchronous read ends a wait for the position of a publication.
    private bool TryCopy<TCopy, TResult>(ref RootEntry entry, ref TCopy copy, out LatticeRevision revision, out ulong sequence, CancellationToken cancellationToken)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var stamp = TakeEntry(ref entry, _epochs, _clock, cancellationToken, out var state, out var root, out var member, out var at);

        if (state != RootStateEnum.Live)
        {
            revision = default;
            sequence = stamp;

            return false;
        }

        copy.Copy(new RootReader(_arena, Layout, root));
        revision = RevisionOf(_clock.History, stamp, member);
        sequence = at;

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
    public static bool TryTakeLive(ref RootEntry entry, ReadEpochs epochs, PositionClock clock, CancellationToken cancellationToken, out ArenaAddress root, out ulong lastMutation, out uint member)
    {
        if (entry.AcquireState() != RootStateEnum.Live)
        {
            root = default;
            lastMutation = 0;
            member = 0;

            return false;
        }

        lastMutation = TakeEntry(ref entry, epochs, clock, cancellationToken, out var state, out root, out member, out _);

        return state == RootStateEnum.Live;
    }

    // Step 2 of a read, inside the protection: the state, the root and the sequence of the last mutation
    // of the entry as one state, by the stamp of the entry (arena-protocol.md, "The stamp of a root
    // entry"), with the sequence of the database read right after the first load of the stamp, which is
    // the position of the answer; returns the stamp. A stamp above that sequence is a publication whose
    // position is not published yet: the read does not take it, and waits as it waits at the mark, so no
    // entity of a publication is taken in its new state before its position and the position of an answer
    // is never below the stamp it took. The root entry of an insert whose root a publication has not
    // stored yet holds the mark, as its preparation left it (Storage.Roots.RootTable.Add), so it is waited
    // for as well. The token ends the wait, with OperationCanceledException.
    private static ulong TakeEntry(ref RootEntry entry, ReadEpochs epochs, PositionClock clock, CancellationToken cancellationToken, out RootStateEnum state, out ArenaAddress root, out uint member, out ulong at)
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

            state = entry.AcquireState(out member);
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

    // The revision of a state of an entity: the history of the database with the number of the member of the
    // batch that made the state in its high word, and the sequence of the state. A single write has the
    // member 0, so its revision is the history and the sequence as they are; the members of one batch, which
    // share its sequence, differ in the high word (Storage.Roots.RootEntry.Member).
    public static LatticeRevision RevisionOf(ulong history, ulong lastMutation, uint member) =>
        new(history ^ ((ulong)member << 32), lastMutation);

    // The copy of a step that copies nothing: for a look at whether a match follows (SearchHasMore). A
    // value type, so that the step is compiled for it without virtual dispatch, as for every copy.
    private struct NoCopy : IRootCopy<object>
    {
        public readonly void Copy(in RootReader reader)
        {
        }

        public readonly object Build() => throw new InvalidOperationException("A look at whether a match follows builds nothing.");

        public readonly void Return()
        {
        }
    }
}
