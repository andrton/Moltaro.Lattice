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

// Offline replay into the opening master's only arena. No child or caller
// can see a prefix. A failed open discards the entire arena. Each complete
// entry must pass integrity and schema checks and reserve what it publishes
// before publication; the secondary indexes are built once, after the last
// entry, and a value of a unique index held twice then is damage
// (milestone-1-engine-contract.md, "Independent base, journal and recovery").
//
// Only this enumeration mutates the reverse lookup. It holds one handle
// per live lifetime so even a delete of an arbitrarily large key can use a
// fixed journal record. The counter, unlike the lookup, includes deletions.
internal sealed class JournalReplay(DatabaseParts parts)
{
    private static readonly IEqualityComparer<(long Id, RootHandle Handle)> ById =
        EqualityComparer<(long Id, RootHandle Handle)>.Create(
            static (left, right) => left.Id == right.Id,
            static pair => pair.Id.GetHashCode());

    private readonly ChargedSet<(long Id, RootHandle Handle)> _live = new(ById, parts.Arena.Budget);
    private readonly BlockImport _import = new(parts.Arena);
    private long _lastRootId;

    public static async Task ReplayAsync(ILatticePersistenceSession session, DatabaseParts parts, CancellationToken cancellationToken)
    {
        var head = session.HeadAtOpen;
        var replay = new JournalReplay(parts);
        parts.Publisher.DeferIndexes();

        // Receipts may expire before the journal is retired. Check each ID
        // against the whole prefix in one pass. This temporarily charges one
        // key per entry, including no-ops. History is common to the store.
        var seen = new ChargedSet<(long Generation, Guid Value)>(
            EqualityComparer<(long, Guid)>.Default, parts.Arena.Budget);
        try
        {
            await foreach (var entry in session.ReadJournalAsync(0, head.Sequence, cancellationToken).ConfigureAwait(false))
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

                    replay.Apply(payload, count, entry.Sequence, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (parts.Clock.Sequence != head.Sequence || replay._lastRootId != head.LastRootId)
            {
                throw Damaged();
            }

            lock (parts.Writes)
            {
                parts.Publisher.BuildIndexes();
            }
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
            replay._live.Release();
            replay._import.Dispose();
        }
    }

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

    // Under the write lock. All members resolve against the same predecessor.
    // In particular a batch can exchange two unique values.
    private void Apply(ReadOnlySequence<byte> payload, int count, ulong sequence, CancellationToken cancellationToken)
    {
        var input = new SequenceReader<byte>(payload);
        var budget = parts.Arena.Budget;
        var changes = budget.Allocate<PreparedChange>(count);
        TransactionKeys? keys = null;
        try
        {
            if (count > 1)
            {
                keys = new TransactionKeys(count, budget);
            }

            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ref var change = ref changes[index];
                change = Prepare(ref input);
                if (keys is not null && (change.Member == 0 || (index > 0 && change.Member <= changes[index - 1].Member) ||
                    !keys.TryAdd(change.Table, change.Key)))
                {
                    throw Damaged();
                }
            }

            if (!input.End)
            {
                throw Damaged();
            }

            var reservation = parts.Publisher.TryReserve(changes, checksUnique: false, out _);
            if (reservation == ReservationEnum.RefusedForMemory)
            {
                throw NoMemory();
            }

            if (reservation != ReservationEnum.Reserved)
            {
                throw Damaged();
            }

            parts.Publisher.TopUp(changes);
            parts.Publisher.PublishBeforePosition(changes, sequence);
            parts.Publisher.PublishPositionAndAfter(changes, sequence, publishesPosition: true);
            parts.Retired.AfterWrite();
        }
        finally
        {
            keys?.Release();
            budget.Release(changes);
        }
    }

    private PreparedChange Prepare(ref SequenceReader<byte> input)
    {
        if (!input.TryRead(out var code) || !input.TryReadLittleEndian(out int typeId) ||
            !input.TryReadLittleEndian(out int member) || member < 0 ||
            !input.TryReadLittleEndian(out long id) || !input.TryReadLittleEndian(out long mutation) ||
            !parts.Tables.TryGetStored((uint)typeId, out var table))
        {
            throw Damaged();
        }

        var kind = (ChangeKindEnum)code;
        var handle = default(RootHandle);
        var previous = default(ArenaAddress);
        var key = default(EntityKey);
        if (kind == ChangeKindEnum.Insert)
        {
            if (mutation != 0 || id != checked(++_lastRootId))
            {
                throw Damaged();
            }
        }
        else
        {
            if (mutation == 0 || !_live.TryGet((id, default), out var live))
            {
                throw Damaged();
            }

            handle = live.Handle;
            ref var entry = ref parts.Roots.Entry(handle);
            if (entry.TypeId != (uint)typeId || entry.LastMutationSequence != (ulong)mutation)
            {
                throw Damaged();
            }

            previous = entry.Root;
            key = StoredKey(table, previous);
        }

        if (kind == ChangeKindEnum.Delete)
        {
            _live.Remove((id, handle));
            return new PreparedChange(kind, table, key, handle, default, previous) { Member = (uint)member };
        }

        RootUpdate? update = null;
        if (code == Journal.Update)
        {
            kind = ChangeKindEnum.Replace;
            if (!input.TryReadLittleEndian(out long length) || length < 0 || length > input.Remaining)
            {
                throw Damaged();
            }

            var body = new SequenceReader<byte>(input.UnreadSequence.Slice(0, length));
            input.Advance(length);
            var commands = UpdateCommands.ReadEffect(table.Layout, ref body, rfcGuids: true);
            update = new RootUpdate(parts.Arena, table.Layout, previous, commands.AsSpan());
        }
        else if (kind is ChangeKindEnum.Insert or ChangeKindEnum.Replace)
        {
            return PlaceImage(ref input, kind, table, typeId, member, id, key, handle, previous);
        }
        else
        {
            throw Damaged();
        }

        var root = RootValues.Place(parts.Arena, table.Layout, handle, null, out _, out _, update);
        if (root.IsNull)
        {
            throw NoMemory();
        }

        return new PreparedChange(kind, table, key, handle, root, previous) { Member = (uint)member };
    }

    // An inserted or replaced root travels as the image a child loads: it is checked
    // whole against the layout before any of it reaches the arena.
    private PreparedChange PlaceImage(ref SequenceReader<byte> input, ChangeKindEnum kind, EntityTable table,
        int typeId, int member, long id, EntityKey key, RootHandle handle, ArenaAddress previous)
    {
        if (!input.TryReadLittleEndian(out long length) || length < 0 || length > input.Remaining)
        {
            throw Damaged();
        }

        var body = new SequenceReader<byte>(input.UnreadSequence.Slice(0, length));
        input.Advance(length);
        var received = _import.Check(ref body, table.Layout);
        if (!body.End)
        {
            throw Damaged();
        }

        var decoded = ReceivedKey.Of(table, _import, received);
        if (kind == ChangeKindEnum.Insert)
        {
            if (table.TryFind(decoded, out _, out _))
            {
                throw Damaged();
            }

            key = decoded;
            handle = parts.Roots.Add((uint)typeId);
            parts.Roots.Entry(handle).StoredRootId = id;
            _live.Add((id, handle));
        }
        else if (!key.AttemptedKey().Equals(decoded.AttemptedKey()))
        {
            // Equality under the schema would also allow another spelling.
            throw Damaged();
        }

        var root = _import.Place(received, handle, out _);
        if (root.IsNull)
        {
            throw NoMemory();
        }

        return new PreparedChange(kind, table, key, handle, root, previous) { Member = (uint)member };
    }

    private EntityKey StoredKey(EntityTable table, ArenaAddress root)
    {
        var reader = new RootReader(parts.Arena, table.Layout, root);
        var values = new object?[table.EntityType.FieldsByOrdinal.Length];
        foreach (var field in table.EntityType.PrimaryKey)
        {
            values[field.Ordinal] = reader.GetNested(field);
        }

        return KeyArgument.OfValues(table, values);
    }

    private static LatticeException Damaged(Exception? cause = null) =>
        new(LatticeErrorEnum.Unavailable, "The journal does not contain a valid committed prefix.", cause);

    private static LatticeException NoMemory() =>
        new(LatticeErrorEnum.Unavailable, "The committed journal could not be replayed within the available memory.");
}
