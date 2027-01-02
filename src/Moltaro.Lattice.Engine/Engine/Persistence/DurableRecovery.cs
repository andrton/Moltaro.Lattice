using System.Buffers;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Roots.Edits;

namespace Moltaro.Lattice.Engine.Persistence;

// The recovery of a Durable master at its open, into its only arena: the saved base in runs (BaseRuns), then the journal,
// one publication per entry (docs/design/checkpoint-and-load.md, "Checkpoint", and milestone-1-engine-contract.md,
// "Independent base, journal and recovery"). Each placement and publication is under the lock of the writes, and everything
// placed is checked and reserved first. A recovery that was given up can come to that lock once the close has let go of the
// data, so it reaches the data only in a hold, and each hold looks at the token first.
internal sealed class DurableRecovery
{
    private static readonly IEqualityComparer<(long Number, RootHandle Handle)> ByNumber =
        EqualityComparer<(long Number, RootHandle Handle)>.Create(
            static (left, right) => left.Number == right.Number,
            static pair => pair.Number.GetHashCode());

    private readonly DatabaseParts _parts;

    private readonly UnsavedChanges _unsaved;

    // The reverse lookup from the number of a lifetime to its handle, one handle per live lifetime, so that a delete
    // of a key of any length takes a fixed journal record. Only recovery holds it.
    private readonly ChargedSet<(long Number, RootHandle Handle)> _live;

    // The numbers of the lifetimes whose state the base lost and whose delete the journal still owes.
    private readonly ChargedSet<long> _missing;

    private readonly BlockImport _import;

    // The scratch of the placement of a run of the base (BaseRuns): its changes, its stamps and its keys, which
    // the primary index holds only once the run is published.
    private readonly PreparedChange[] _runChanges;

    private readonly ulong[] _runStamps;

    private readonly TransactionKeys _runKeys;

    // The last number given to a lifetime up to the position of the base, and since, as the journal gives them.
    // Unlike the lookup, the counter counts deleted lifetimes too.
    private readonly long _baseLastNumber;

    private long _lastNumber;

    // By entity type, the inserts less the deletes of the journal replayed, those the rule skipped included.
    private readonly Dictionary<uint, long> _journalCounts = [];

    private long _baseRoots;

    private long _baseBytes;

    private long _applied;

    private long _skipped;

    private DurableRecovery(DatabaseParts parts, UnsavedChanges unsaved, long baseLastNumber)
    {
        _parts = parts;
        _unsaved = unsaved;
        _live = new(ByNumber, parts.Arena.Budget);
        _missing = new(EqualityComparer<long>.Default, parts.Arena.Budget);
        _import = new(parts.Arena);
        _runChanges = parts.Arena.Budget.Allocate<PreparedChange>(CheckpointBatch.MostRoots);
        _runStamps = parts.Arena.Budget.Allocate<ulong>(CheckpointBatch.MostRoots);
        _runKeys = new(CheckpointBatch.MostRoots, parts.Arena.Budget);
        _baseLastNumber = baseLastNumber;
        _lastNumber = baseLastNumber;
    }

    // One call to the provider (ProviderCall), from the first row to the end of the journal, with no change of thread for a row
    // or an entry.
    public static Task<RecoveryReport> RecoverAsync(ILatticePersistenceSession session, DatabaseParts parts, UnsavedChanges unsaved,
        CancellationToken end, TimeSpan rest, TimeProvider time) =>
        ProviderCall.MakeAsync(call => RunAsync(session, parts, unsaved, call), end, rest, time);

    private static async Task<RecoveryReport> RunAsync(ILatticePersistenceSession session, DatabaseParts parts,
        UnsavedChanges unsaved, CancellationTokenSource call)
    {
        var cancellationToken = call.Token;
        var head = session.HeadAtOpen;
        var tables = parts.Tables.InSchemaOrder;
        var state = BaseState.Read(head, session.Catalog.Span, tables);
        var recovery = new DurableRecovery(parts, unsaved, state?.LastRootId ?? 0);

        // Receipts may expire before the journal is retired. Check each ID
        // against the whole tail in one pass. This temporarily charges one
        // key per entry, including no-ops. History is common to the store.
        var seen = new ChargedSet<(long Generation, Guid Value)>(
            EqualityComparer<(long, Guid)>.Default, parts.Arena.Budget);
        var entries = 0L;
        var journalBytes = 0L;
        try
        {
            lock (parts.Writes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                parts.Publisher.DeferIndexes();
                if (state is not null)
                {
                    ChildLoad.PresizeIndexes(tables, parts.Roots, parts.Writes, state.Counts, parts.Arena.Budget);
                }
            }

            await using (var runs = new BaseRuns(session, parts.Arena.Budget, call))
            {
                while (await runs.NextAsync(cancellationToken).ConfigureAwait(false) is { } run)
                {
                    lock (parts.Writes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        recovery.Load(run, head);
                    }

                    runs.Placed(run);
                }
            }

            if (head.BaseSequence > head.Sequence)
            {
                throw Damaged();
            }

            lock (parts.Writes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                parts.Clock.Publish(head.BaseSequence);
            }

            await foreach (var entry in session.ReadJournalAsync(head.BaseSequence, head.Sequence, cancellationToken).ConfigureAwait(false))
            {
                var previous = parts.Clock.Sequence;
                if (previous >= head.Sequence || entry.Sequence != previous + 1 ||
                    !entry.OperationId.IsValid || entry.OperationId.History != parts.Clock.History)
                {
                    throw Damaged();
                }

                if (!Journal.TryOpen(entry, parts.Schema.Version, out var leadership, out var payload, out var count))
                {
                    throw Damaged();
                }

                lock (parts.Writes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!seen.Add((entry.OperationId.Generation, entry.OperationId.Value)))
                    {
                        throw Damaged();
                    }

                    recovery.Apply(payload, count, entry.Sequence, leadership, cancellationToken);
                }

                entries++;
                journalBytes += entry.Effects.Length;
            }

            lock (parts.Writes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (parts.Clock.Sequence != head.Sequence || recovery._lastNumber != head.LastRootId || recovery._missing.Count != 0 ||
                    !recovery.HasEveryRoot(state))
                {
                    throw Damaged();
                }

                parts.Publisher.BuildIndexes();
            }

            if (entries != 0)
            {
                unsaved.Replayed(journalBytes);
            }

            return new RecoveryReport(recovery._baseRoots, recovery._baseBytes, entries, recovery._applied, recovery._skipped);
        }
        catch (LatticeException exception) when (exception.Error != LatticeErrorEnum.Unavailable)
        {
            throw Damaged(exception);
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            throw Damaged(exception);
        }
        finally
        {
            seen.Release();
            recovery._live.Release();
            recovery._missing.Release();
            recovery._import.Dispose();
            parts.Arena.Budget.Release(recovery._runChanges);
            parts.Arena.Budget.Release(recovery._runStamps);
            recovery._runKeys.Release();
        }
    }

    // Each entity type holds the roots the base held at its position, plus the inserts and less the deletes of the
    // journal after it: a base that lost a row has fewer. Only a count after the replay holds for a fuzzy base.
    private bool HasEveryRoot(BaseState? state)
    {
        var tables = _parts.Tables.InSchemaOrder;
        for (var index = 0; index < tables.Count; index++)
        {
            var atBase = state?.Counts[index] ?? 0;
            if (tables[index].Count != atBase + _journalCounts.GetValueOrDefault((uint)tables[index].EntityType.Id))
            {
                return false;
            }
        }

        return true;
    }

    internal static LatticeException Damaged(Exception? cause = null) =>
        new(LatticeErrorEnum.Unavailable, "The saved base and the journal do not contain a valid committed prefix.", cause);

    private static LatticeException NoMemory() =>
        new(LatticeErrorEnum.Unavailable, "The committed prefix could not be recovered within the available memory.");

    // Under the write lock: places the roots of the run and publishes them together, each with the stamp of
    // its last mutation, as roots of a load. The position is published once the whole base is placed.
    private void Load(BaseRun run, in LatticePersistenceHead head)
    {
        _runKeys.Clear();
        var changes = _runChanges.AsSpan(0, run.Count);
        var stamps = _runStamps.AsSpan(0, run.Count);
        for (var index = 0; index < run.Count; index++)
        {
            ref readonly var row = ref run[index];
            if (!_parts.Tables.TryGetStored(row.TypeId, out var table) || row.LastMutation == 0 ||
                row.LastMutation > head.Sequence || row.RootId <= 0 || row.RootId > head.LastRootId ||
                _live.Contains((row.RootId, default)))
            {
                throw Damaged();
            }

            // A key of an earlier run is published; one of this run is not yet.
            var key = CheckImage(table, run.Image(index), out var received);
            if (table.TryFind(key, out _, out _) || !_runKeys.TryAdd(table, key))
            {
                throw Damaged();
            }

            var handle = _parts.Roots.Add(row.TypeId);
            _parts.Roots.Entry(handle).LifetimeNumber = row.RootId;
            _live.Add((row.RootId, handle));
            var root = PlaceImage(received, handle);
            changes[index] = new PreparedChange(ChangeKindEnum.Insert, table, key, handle, root, default) { Member = row.MemberMark };
            stamps[index] = row.LastMutation;
            _baseRoots++;
            _baseBytes += row.RowLength;
        }

        Reserve(changes);
        _parts.Publisher.PublishLoaded(changes, stamps);
        _parts.Retired.AfterWrite();
        changes.Clear();
    }

    // Under the write lock. All members resolve against the same predecessor; in particular a batch can
    // exchange two unique values. The members the rule skips are read and checked, and change nothing. The
    // publication makes the member marks from the leadership that wrote the entry, as that master made them.
    private void Apply(ReadOnlySequence<byte> payload, int count, ulong sequence, long leadership, CancellationToken cancellationToken)
    {
        var input = new SequenceReader<byte>(payload);
        var budget = _parts.Arena.Budget;
        var changes = budget.Allocate<PreparedChange>(count);
        TransactionKeys? keys = null;
        try
        {
            if (count > 1)
            {
                keys = new TransactionKeys(count, budget);
            }

            var prepared = 0;
            var lastMember = 0u;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryPrepare(ref input, sequence, out changes[prepared], out var member))
                {
                    _skipped++;
                }
                else if (keys is not null && !keys.TryAdd(changes[prepared].Table, changes[prepared].Key))
                {
                    throw Damaged();
                }
                else
                {
                    prepared++;
                }

                if (count > 1 && (member == 0 || (index > 0 && member <= lastMember)))
                {
                    throw Damaged();
                }

                lastMember = member;
            }

            if (!input.End)
            {
                throw Damaged();
            }

            Publish(changes.AsSpan(0, prepared), sequence, leadership);
            _applied += prepared;
        }
        finally
        {
            keys?.Release();
            budget.Release(changes);
        }
    }

    private void Publish(Span<PreparedChange> changes, ulong stamp, long leadership)
    {
        Reserve(changes);
        _parts.Publisher.PublishBeforePosition(changes, stamp, leadership);
        _parts.Publisher.PublishPositionAndAfter(changes, stamp, publishesPosition: true);
        _parts.Retired.AfterWrite();
    }

    // Reserves what the publication of the changes uses, and tops the reserves of the indexes up.
    private void Reserve(Span<PreparedChange> changes)
    {
        var reservation = _parts.Publisher.TryReserve(changes, checksUnique: false, out _);
        if (reservation == ReservationEnum.RefusedForMemory)
        {
            throw NoMemory();
        }

        if (reservation != ReservationEnum.Reserved)
        {
            throw Damaged();
        }

        _parts.Publisher.TopUp(changes);
    }

    // Reads one effect and prepares its change; false when the rule of recovery skips it. A root the base lost,
    // because a checkpoint removed it after a delete or kept only a newer root of its key, is missing: its
    // effects are skipped, and its delete must follow in the journal.
    private bool TryPrepare(ref SequenceReader<byte> input, ulong sequence, out PreparedChange change, out uint member)
    {
        if (!Journal.TryReadEffect(ref input, out var effect) || !_parts.Tables.TryGetStored(effect.TypeId, out var table))
        {
            throw Damaged();
        }

        member = effect.Member;
        change = default;
        var kind = effect.Kind;
        if (kind != ChangeKindEnum.Replace)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(_journalCounts, effect.TypeId, out _) += kind == ChangeKindEnum.Insert ? 1 : -1;
        }

        var number = effect.LifetimeNumber;
        var mutation = effect.LastMutation;
        var body = effect.Body;
        var live = _live.TryGet((number, default), out var found);
        if (kind == ChangeKindEnum.Insert)
        {
            if (mutation != 0 || number != checked(++_lastNumber))
            {
                throw Damaged();
            }

            if (live)
            {
                // The base holds the root this insert made, at this sequence or later.
                ref readonly var held = ref _parts.Roots.Entry(found.Handle);
                if (held.TypeId != effect.TypeId || held.LastMutationSequence < sequence)
                {
                    throw Damaged();
                }

                CheckSkipped(table, body);
                return false;
            }

            return PrepareInsert(table, body, number, sequence, member, ref change);
        }

        if (mutation == 0)
        {
            throw Damaged();
        }

        if (!live)
        {
            // A root the base lost: one that was there at its position, or whose insert was skipped.
            if (!_missing.Contains(number) && number > _baseLastNumber)
            {
                throw Damaged();
            }

            if (kind == ChangeKindEnum.Delete)
            {
                _missing.Remove(number);
                _unsaved.Record(number, sequence);
            }
            else
            {
                _missing.Add(number);
                CheckSkipped(table, body, effect.IsUpdate);
            }

            return false;
        }

        var handle = found.Handle;
        ref var entry = ref _parts.Roots.Entry(handle);
        if (entry.TypeId != effect.TypeId)
        {
            throw Damaged();
        }

        if (entry.LastMutationSequence >= sequence)
        {
            // The base holds an image at or past this change; a deleted root holds none.
            if (kind == ChangeKindEnum.Delete)
            {
                throw Damaged();
            }

            CheckSkipped(table, body, effect.IsUpdate);
            return false;
        }

        if (entry.LastMutationSequence != (ulong)mutation)
        {
            throw Damaged();
        }

        var previous = entry.Root;
        var key = StoredKey(table, previous);
        if (kind == ChangeKindEnum.Delete)
        {
            _live.Remove((number, handle));
            _unsaved.Record(number, sequence);
            change = new PreparedChange(kind, table, key, handle, default, previous) { Member = member };
            return true;
        }

        if (effect.IsUpdate)
        {
            var reader = new SequenceReader<byte>(body);
            var commands = UpdateCommands.ReadEffect(table.Layout, ref reader, rfcGuids: true);
            var update = new RootUpdate(_parts.Arena, table.Layout, previous, commands.AsSpan());
            var updated = RootValues.Place(_parts.Arena, table.Layout, handle, null, out _, out _, update);
            if (updated.IsNull)
            {
                throw NoMemory();
            }

            change = new PreparedChange(ChangeKindEnum.Replace, table, key, handle, updated, previous) { Member = member };
            return true;
        }

        var replaced = CheckImage(table, body, out var received);
        if (!key.AttemptedKey().Equals(replaced.AttemptedKey()))
        {
            // Equality under the schema would also allow another spelling.
            throw Damaged();
        }

        change = new PreparedChange(kind, table, key, handle, PlaceImage(received, handle), previous) { Member = member };
        return true;
    }

    // An insert of a key the base does not hold places its root; one whose key a root of the base holds at
    // this sequence or later is skipped, and its lifetime is missing until its delete.
    private bool PrepareInsert(EntityTable table, ReadOnlySequence<byte> body, long number, ulong sequence, uint member,
        ref PreparedChange change)
    {
        var key = CheckImage(table, body, out var received);
        if (table.TryFind(key, out var holder, out _))
        {
            if (_parts.Roots.Entry(holder).LastMutationSequence < sequence)
            {
                throw Damaged();
            }

            _import.CheckSkippedCollections(received);
            _missing.Add(number);
            return false;
        }

        var handle = _parts.Roots.Add((uint)table.EntityType.Id);
        _parts.Roots.Entry(handle).LifetimeNumber = number;
        _live.Add((number, handle));
        change = new PreparedChange(ChangeKindEnum.Insert, table, key, handle, PlaceImage(received, handle), default) { Member = member };
        return true;
    }

    // An inserted or replaced root travels as the image a child loads: it is checked whole against the
    // layout before any of it reaches the arena.
    private EntityKey CheckImage(EntityTable table, in ReadOnlySequence<byte> body, out ReceivedRoot received)
    {
        var reader = new SequenceReader<byte>(body);
        received = _import.Check(ref reader, table.Layout);
        if (!reader.End)
        {
            throw Damaged();
        }

        return ReceivedKey.Of(table, _import, received);
    }

    private ArenaAddress PlaceImage(in ReceivedRoot received, RootHandle handle)
    {
        var root = _import.Place(received, handle, out _);
        return root.IsNull ? throw NoMemory() : root;
    }

    // A skipped effect is checked as an applied one is, and places nothing.
    private void CheckSkipped(EntityTable table, in ReadOnlySequence<byte> body, bool update = false)
    {
        if (update)
        {
            var reader = new SequenceReader<byte>(body);
            UpdateCommands.ReadEffect(table.Layout, ref reader, rfcGuids: true);
            return;
        }

        if (!body.IsEmpty)
        {
            CheckImage(table, body, out var received);
            _import.CheckSkippedCollections(received);
        }
    }

    private EntityKey StoredKey(EntityTable table, ArenaAddress root)
    {
        var reader = new RootReader(_parts.Arena, table.Layout, root);
        var values = new object?[table.EntityType.FieldsByOrdinal.Length];
        foreach (var field in table.EntityType.PrimaryKey)
        {
            values[field.Ordinal] = reader.GetNested(field);
        }

        return KeyArgument.OfValues(table, values);
    }
}
