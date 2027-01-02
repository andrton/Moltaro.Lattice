using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Entities;

// Where one search through a secondary index stands between two steps, with its read limits and its direction: plain state
// of its one caller, which holds the bound key beside it, and which the step reads and moves (EntityTable.TrySearch). What a
// walk of more than one entity needs lies behind one reference (WalkProgress, FirstKey). How a search goes on, ends and
// fails: docs/design/ordered-index.md, "The search by a full key" and "How a range is walked".
internal struct IndexSearch
{
    // The read limits of the options and what the search has spent of them, which the step checks and
    // moves where it lies.
    public ReadLimits Limits;

    // The forward search of a lazy Find through the index, without an offset or a retained answer.
    public IndexSearch(ReadSettings settings, SecondaryIndex index, in IndexKey key)
    {
        Limits = new ReadLimits(settings);
        FullKey = IndexWalk.IsFullKey(index.Layout, key);
        EndsAtItsEntity = FullKey && index.IsUnique && !HasNull(key);
    }

    // The search of Find with options through the index by the key, a full key or not, in the direction given, which
    // skips the matches of its Offset and holds its answer until it returns.
    public IndexSearch(ReadSettings settings, SecondaryIndex index, in IndexKey key, bool reverse, int offset)
        : this(settings, index, key)
    {
        Reverse = reverse;
        Offset = offset;
        HoldsAnswer = true;
    }

    // Whether the key gives every part of the index and no range, a run of one key
    // (Indexes.IndexWalk.IsFullKey), decided once for the search: such a search stands at an identity in the
    // run (From), any other after the entry of the entity it returned last (WalkProgress.Last).
    public bool FullKey { get; }

    // Whether the entity a step returns, or passes over by Offset, ends the search: by the full key of a unique index with no
    // null part, whose value has one owner at most (docs/design/ordered-index.md, "The search by a full key"). Decided once for
    // a search, and anew for each value of a set (StartOver).
    public bool EndsAtItsEntity { get; private set; }

    // For a search by a full key: in the index order, the identity the next step starts at, after the last
    // entity returned; in its reverse, the identity the next step stays before, that of the last entity
    // returned. Default before the first step, which starts at the start in either direction.
    public RootHandle From { get; set; }

    // The sequence at which a step that returned an entity saw the end of the search, 0 while none did: a
    // step that copies an entity has a sequence of 1 at least, the sequence of the write that made it.
    public ulong EndsAt { get; set; }

    // Whether the search walks the reverse of the index order.
    public bool Reverse { get; }

    // The matches the search still passes over before it returns one.
    public int Offset { get; set; }

    // Whether the search holds its answer until it returns, as Find with options does, which counts against the
    // memory limit of a read once it has a WalkProgress.
    public bool HoldsAnswer { get; }

    // What the walk remembers between two steps, in the one reference the search holds for it: nothing; the
    // key a lazy search by a full key kept of its first entity, until its next step makes the set (FirstKey);
    // or what a walk of more than one entity needs (WalkProgress).
    private object? _remembered;

    // What only a walk of more than one entity needs; null until a step makes it.
    public WalkProgress? Progress
    {
        readonly get => _remembered as WalkProgress;
        set => _remembered = value;
    }

    // The key a lazy search by a full key kept of its first entity, until its next step makes the set; null
    // otherwise. Letting go of the progress lets go of it too.
    public readonly FirstKey? First => _remembered as FirstKey;

    // Where the search stands: the identity a search by a full key goes on from, the sequence of an end a step
    // saw, and no key kept of a first entity.
    public readonly (RootHandle From, ulong EndsAt, FirstKey? First) Place => (From, EndsAt, null);

    // The look of a round of the step that started at the timestamp (ReadLimits.FailureOfRound): the token, a
    // failure the search kept and the time limit. On a failure of a limit it lets go of what the search
    // remembers: a search that failed returns nothing more, and every later step fails at the failure the
    // read limits keep before it would read it.
    //
    // Not inlined. Inlined into the step of a search (EntityTable.Step) with the look of the read limits inside
    // it, it takes the room the JIT gives to inlining there, and the look into the keys a lazy Find returned
    // (ReturnedKeys.Contains), made for every entity it meets, becomes a call. In the JIT listing of a Release
    // build of the step over RecordCopy, inlined: 5,372 bytes and a call of Contains; called: 4,953 bytes with
    // Contains inline, and this one call for a round of the step.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void CheckRound(long started, CancellationToken cancellationToken, string entityName, string? indexName)
    {
        if (Limits.FailureOfRound(started, cancellationToken, entityName, indexName) is { } failure)
        {
            Progress = null;

            throw failure;
        }
    }

    // For a search by several keys (Sets.SearchByKeys), which is a search for each of them: stands at the start of
    // the next key. What counts for all of them stays: the limits, the Offset left and the keys returned.
    public void StartOver(SecondaryIndex index, in IndexKey key)
    {
        From = default;
        EndsAt = 0;
        EndsAtItsEntity = FullKey && index.IsUnique && !HasNull(key);
        Progress!.StartOver();
    }

    // The refusal of a step of the search after the close, a fault or the end of the load it began in
    // (Lifecycle.LifecycleState.ReadRefusal): the search is over for good and lets go of what it remembers,
    // as when a read limit fails it.
    [DoesNotReturn]
    public void RefuseForState(LifecycleState state)
    {
        Progress = null;

        throw state.ReadRefusal();
    }

    // Outside read protection. Check the joint peak before allocating
    // either the returned key or the position that goes with it.
    public void MakeRoom(PartSizes? key, PartSizes entry, CancellationToken cancellationToken, string entityName, string indexName)
    {
        var progress = Progress!;
        if (Limits.LimitsMemory)
        {
            CheckMemory(progress.BytesWithRoomFor(key, entry), cancellationToken, entityName, indexName);
        }

        progress.MakeRoom(key, entry);
    }

    // The look at the memory (ReadLimits.FailureOfMemory): the token, then whether the search would hold more
    // bytes than the memory limit; on a failure of the limit it lets go of what it remembers, as CheckRound
    // does. Every place a search looks at the memory limit looks through here.
    public void CheckMemory(long bytes, CancellationToken cancellationToken, string entityName, string? indexName)
    {
        if (Limits.FailureOfMemory(bytes, cancellationToken, entityName, indexName) is { } failure)
        {
            Progress = null;

            throw failure;
        }
    }

    // The entity the last step returned was built and is returned: the search stands at the place that step
    // gave, past the entity, and what only a walk needs takes what the step staged. A build that fails calls
    // nothing here, and the search stays before that entity: From and EndsAt are as they were before the step,
    // but for a round of the step that ended at the bound of its work, where a search by a full key stood at
    // the identity of the entry it ended before (EntityTable.StandAt); and the entry a search of any other
    // key stands at (WalkProgress.Last) may also have moved in such a round. Either lies before that entity,
    // after entries it returned none of and whose matches skipped by Offset it remembered, so the next step
    // still meets the entity and counts none of those twice. What the failed step staged stays until the
    // next step that returns an entity stages anew over it, before anything commits it; a key the failed step
    // kept of a first entity (FirstKey) comes only with the place, so it is not taken either. The sequence is
    // that of the answer of the step: a search that ends at its entity (EndsAtItsEntity) ends there, where
    // the entity held the value and no other root did.
    // Inlined into the step of a set (SetOperations.Next): the choice of the end takes it over the inline
    // budget of the JIT, which would leave one call more for every entity a search returns (JIT listing of
    // Next).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Commit((RootHandle From, ulong EndsAt, FirstKey? First) place, ulong sequence)
    {
        From = place.From;
        EndsAt = EndsAtItsEntity ? sequence : place.EndsAt;

        if (place.First is { } first)
        {
            _remembered = first;

            return;
        }

        Progress?.Commit();
    }

    // Whether a value of the key is null.
    private static bool HasNull(in IndexKey key)
    {
        for (var place = 0; place < key.Count; place++)
        {
            if (key.ValueAt(place).IsNull)
            {
                return true;
            }
        }

        return false;
    }
}
