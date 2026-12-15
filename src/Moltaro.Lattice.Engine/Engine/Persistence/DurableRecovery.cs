using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Roots.Edits;

namespace Moltaro.Lattice.Engine.Persistence;

// The recovery of a Durable master at its open, offline, into its only arena: the saved base, in runs of
// roots placed and published together as roots of a load (BaseRun), then the journal after the position of
// the base, one publication per entry (docs/design/checkpoint-and-load.md; milestone-1-engine-contract.md,
// "Independent base, journal and recovery"). No child or caller can see a prefix, and a failed open
// discards the whole arena. Every row
// and every entry must pass its digest and the checks of the schema, and reserve what it publishes before
// publication; the secondary indexes are built once, at the end, and a value of a unique index held twice
// then is damage.
//
// The base may hold images newer than its position: a checkpoint copies each root as it is when it
// reaches it, and one that ended between its saves leaves rows newer than the position it kept. So an
// effect of the journal whose root already holds an image at or past its sequence is skipped, and a
// write batch that straddles the position is applied with the members the base holds skipped. A root
// the base lost because a checkpoint removed it after a delete, or kept only under a newer root of its
// key, is missing: its effects are skipped, and its delete must follow in the journal. A damaged row is
// never skipped.
//
// Only this class changes the reverse lookup from stored root ID to handle, which holds one handle per
// live lifetime, so that a delete of a key of any length takes a fixed journal record. The counter of
// stored root IDs, unlike the lookup, counts deleted lifetimes too.
internal sealed class DurableRecovery
{
    private static readonly IEqualityComparer<(long Id, RootHandle Handle)> ById =
        EqualityComparer<(long Id, RootHandle Handle)>.Create(
            static (left, right) => left.Id == right.Id,
            static pair => pair.Id.GetHashCode());

    private readonly DatabaseParts _parts;

    private readonly UnsavedChanges _unsaved;

    private readonly ChargedSet<(long Id, RootHandle Handle)> _live;

    // The stored root IDs whose state the base lost and whose delete the journal still owes.
    private readonly ChargedSet<long> _missing;

    private readonly BlockImport _import;

    // The rows of the base read and not placed yet, and the scratch of their placement: their changes, their
    // stamps and their keys, which the primary index holds only once the run is published.
    private readonly BaseRun _run;

    private readonly PreparedChange[] _runChanges;

    private readonly ulong[] _runStamps;

    private readonly TransactionKeys _runKeys;

    // The stored root IDs given out up to the position of the base, and since, as the journal gives them.
    private readonly long _baseLastRootId;

    private long _lastRootId;

    private long _baseRoots;

    private long _baseBytes;

    private long _applied;

    private long _skipped;

    private DurableRecovery(DatabaseParts parts, UnsavedChanges unsaved, long baseLastRootId)
    {
        _parts = parts;
        _unsaved = unsaved;
        _live = new(ById, parts.Arena.Budget);
        _missing = new(EqualityComparer<long>.Default, parts.Arena.Budget);
        _import = new(parts.Arena);
        _run = new(parts.Arena.Budget);
        _runChanges = parts.Arena.Budget.Allocate<PreparedChange>(BaseRun.MostRoots);
        _runStamps = parts.Arena.Budget.Allocate<ulong>(BaseRun.MostRoots);
        _runKeys = new(BaseRun.MostRoots, parts.Arena.Budget);
        _baseLastRootId = baseLastRootId;
        _lastRootId = baseLastRootId;
    }

    public static async Task<RecoveryReport> RecoverAsync(ILatticePersistenceSession session, DatabaseParts parts,
        UnsavedChanges unsaved, CancellationToken cancellationToken)
    {
        var head = session.HeadAtOpen;
        var tables = parts.Tables.InSchemaOrder;
        var state = BaseState.Read(head, session.Catalog.Span, tables);
        var recovery = new DurableRecovery(parts, unsaved, state?.LastRootId ?? 0);
        parts.Publisher.DeferIndexes();

        // Receipts may expire before the journal is retired. Check each ID
        // against the whole tail in one pass. This temporarily charges one
        // key per entry, including no-ops. History is common to the store.
        var seen = new ChargedSet<(long Generation, Guid Value)>(
            EqualityComparer<(long, Guid)>.Default, parts.Arena.Budget);
        var entries = 0L;
        var journalBytes = 0L;
        try
        {
            if (state is not null)
            {
                ChildLoad.PresizeIndexes(tables, parts.Roots, parts.Writes, state.Counts, parts.Arena.Budget);
            }

            await foreach (var row in session.ReadBaseAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                recovery._run.Add(row);
                if (recovery._run.IsFull)
                {
                    lock (parts.Writes)
                    {
                        recovery.Load(recovery._run, head);
                    }
                }
            }

            lock (parts.Writes)
            {
                recovery.Load(recovery._run, head);
            }

            if (head.BaseSequence > head.Sequence)
            {
                throw Damaged();
            }

            lock (parts.Writes)
            {
                parts.Clock.Publish(head.BaseSequence);
            }

            await foreach (var entry in session.ReadJournalAsync(head.BaseSequence, head.Sequence, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var previous = parts.Clock.Sequence;
                if (previous >= head.Sequence || entry.Sequence != previous + 1 ||
                    !entry.OperationId.IsValid || entry.OperationId.History != parts.Clock.History)
                {
                    throw Damaged();
                }

                var payload = Verify(entry, parts.Schema.Version, out var count);
                lock (parts.Writes)
                {
                    if (!seen.Add((entry.OperationId.Generation, entry.OperationId.Value)))
                    {
                        throw Damaged();
                    }

                    recovery.Apply(payload, count, entry.Sequence, cancellationToken);
                }

                entries++;
                journalBytes += entry.Effects.Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (parts.Clock.Sequence != head.Sequence || recovery._lastRootId != head.LastRootId || recovery._missing.Count != 0)
            {
                throw Damaged();
            }

            lock (parts.Writes)
            {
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
            recovery._run.Dispose();
            parts.Arena.Budget.Release(recovery._runChanges);
            parts.Arena.Budget.Release(recovery._runStamps);
            recovery._runKeys.Release();
        }
    }

    internal static LatticeException Damaged(Exception? cause = null) =>
        new(LatticeErrorEnum.Unavailable, "The saved base and the journal do not contain a valid committed prefix.", cause);

    private static LatticeException NoMemory() =>
        new(LatticeErrorEnum.Unavailable, "The committed prefix could not be recovered within the available memory.");

    private static ReadOnlySequence<byte> Verify(in LatticeJournalEntry entry, int schemaVersion, out int count)
    {
        var bytes = entry.Effects;
        const int DigestSize = SHA256.HashSizeInBytes;
        var length = bytes.Length - Journal.HeaderSize - DigestSize;
        if (length < 0)
        {
            throw Damaged();
        }

        Span<byte> actual = stackalloc byte[Journal.HeaderSize];
        Span<byte> expected = stackalloc byte[Journal.HeaderSize];
        bytes.Slice(0, Journal.HeaderSize).CopyTo(actual);
        count = BinaryPrimitives.ReadInt32LittleEndian(actual[^sizeof(int)..]);
        Journal.WriteHeader(expected, schemaVersion, entry.Sequence, entry.OperationId, length, count);
        if (!actual.SequenceEqual(expected) || count < 0 || count > length / Journal.EffectSize)
        {
            throw Damaged();
        }

        bytes.Slice(bytes.Length - DigestSize).CopyTo(actual);
        Journal.Digest(bytes.Slice(0, bytes.Length - DigestSize), expected);
        if (!actual[..DigestSize].SequenceEqual(expected[..DigestSize]))
        {
            throw Damaged();
        }

        return bytes.Slice(Journal.HeaderSize, length);
    }

    // Under the write lock: places the roots of the run and publishes them together, each with the stamp of
    // its last mutation, as roots of a load. The position is published once the whole base is placed.
    private void Load(BaseRun run, in LatticePersistenceHead head)
    {
        if (run.Count == 0)
        {
            return;
        }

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

            var input = new SequenceReader<byte>(run.Image(index));
            var received = _import.Check(ref input, table.Layout);
            if (!input.End)
            {
                throw Damaged();
            }

            // A key of an earlier run is published; one of this run is not yet.
            var key = ReceivedKey.Of(table, _import, received);
            if (table.TryFind(key, out _, out _) || !_runKeys.TryAdd(table, key))
            {
                throw Damaged();
            }

            var handle = _parts.Roots.Add(row.TypeId);
            _parts.Roots.Entry(handle).StoredRootId = row.RootId;
            _live.Add((row.RootId, handle));
            var root = _import.Place(received, handle, out _);
            if (root.IsNull)
            {
                throw NoMemory();
            }

            changes[index] = new PreparedChange(ChangeKindEnum.Insert, table, key, handle, root, default) { Member = row.Member };
            stamps[index] = row.LastMutation;
            _baseRoots++;
            _baseBytes += row.RowLength;
        }

        Reserve(changes);
        _parts.Publisher.PublishLoaded(changes, stamps);
        _parts.Retired.AfterWrite();
        changes.Clear();
        run.Clear();
    }

    // Under the write lock. All members resolve against the same predecessor; in particular a batch can
    // exchange two unique values. The members the rule skips are read and checked, and change nothing.
    private void Apply(ReadOnlySequence<byte> payload, int count, ulong sequence, CancellationToken cancellationToken)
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

            Publish(changes.AsSpan(0, prepared), sequence);
            _applied += prepared;
        }
        finally
        {
            keys?.Release();
            budget.Release(changes);
        }
    }

    private void Publish(Span<PreparedChange> changes, ulong stamp)
    {
        Reserve(changes);
        _parts.Publisher.PublishBeforePosition(changes, stamp);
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

    // Reads one effect and prepares its change; false when the rule skips it (see the class).
    private bool TryPrepare(ref SequenceReader<byte> input, ulong sequence, out PreparedChange change, out uint member)
    {
        if (!input.TryRead(out var code) || !input.TryReadLittleEndian(out int typeId) ||
            !input.TryReadLittleEndian(out int number) || number < 0 ||
            !input.TryReadLittleEndian(out long id) || !input.TryReadLittleEndian(out long mutation) ||
            !_parts.Tables.TryGetStored((uint)typeId, out var table))
        {
            throw Damaged();
        }

        member = (uint)number;
        change = default;
        var kind = (ChangeKindEnum)code;
        var image = code is (byte)ChangeKindEnum.Insert or (byte)ChangeKindEnum.Replace;
        if (!image && code != Journal.Update && kind != ChangeKindEnum.Delete)
        {
            throw Damaged();
        }

        var body = image || code == Journal.Update ? ReadBody(ref input) : default;
        var live = _live.TryGet((id, default), out var found);
        if (kind == ChangeKindEnum.Insert)
        {
            if (mutation != 0 || id != checked(++_lastRootId))
            {
                throw Damaged();
            }

            if (live)
            {
                // The base holds the root this insert made, at this sequence or later.
                ref readonly var held = ref _parts.Roots.Entry(found.Handle);
                if (held.TypeId != (uint)typeId || held.LastMutationSequence < sequence)
                {
                    throw Damaged();
                }

                CheckSkipped(table, body);
                return false;
            }

            return PrepareInsert(table, body, id, sequence, member, ref change);
        }

        if (mutation == 0)
        {
            throw Damaged();
        }

        if (!live)
        {
            // A root the base lost: one that was there at its position, or whose insert was skipped.
            if (!_missing.Contains(id) && id > _baseLastRootId)
            {
                throw Damaged();
            }

            if (kind == ChangeKindEnum.Delete)
            {
                _missing.Remove(id);
                _unsaved.Add(id);
            }
            else
            {
                _missing.Add(id);
                CheckSkipped(table, body, code == Journal.Update);
            }

            return false;
        }

        var handle = found.Handle;
        ref var entry = ref _parts.Roots.Entry(handle);
        if (entry.TypeId != (uint)typeId)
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

            CheckSkipped(table, body, code == Journal.Update);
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
            _live.Remove((id, handle));
            _unsaved.Add(id);
            change = new PreparedChange(kind, table, key, handle, default, previous) { Member = member };
            return true;
        }

        if (code == Journal.Update)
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
    private bool PrepareInsert(EntityTable table, ReadOnlySequence<byte> body, long id, ulong sequence, uint member,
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
            _missing.Add(id);
            return false;
        }

        var handle = _parts.Roots.Add((uint)table.EntityType.Id);
        _parts.Roots.Entry(handle).StoredRootId = id;
        _live.Add((id, handle));
        change = new PreparedChange(ChangeKindEnum.Insert, table, key, handle, PlaceImage(received, handle), default) { Member = member };
        return true;
    }

    private static ReadOnlySequence<byte> ReadBody(ref SequenceReader<byte> input)
    {
        if (!input.TryReadLittleEndian(out long length) || length < 0 || length > input.Remaining)
        {
            throw Damaged();
        }

        var body = input.UnreadSequence.Slice(0, length);
        input.Advance(length);
        return body;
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
