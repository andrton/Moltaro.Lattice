using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Roots.Edits;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Writes;

// What a write does to the engine: its preparation (TryPrepare, TryPrepareBatch) and its publication
// (Publish), for the write coordinator, which decides when each runs and calls every member of this class
// under the lock of the writes (WriteCoordinator). Insert, replace, upsert and delete, with or without an
// expected revision (docs/decisions/mutation-commands.md). docs/design/write-path.md, "What the executor
// does", walks through the steps, a forwarded write and the composition of a revision.
//
// The arena, the table of root entries, the primary indexes and the retired list
// take no lock and have one changing thread at a time: the holder of the lock of the writes, which
// therefore reads an index and the roots of its entries without the protection of reads. Reads take no
// lock: they are protected by epochs, and what a read could still reach is retired, not freed
// (Protection). Publication takes the position clock's gate or an individual delivery cursor's
// gate inside the lock of the writes, never in the opposite order.
//
// What it guarantees. A preparation checks the condition of a write against the state every earlier
// write of its entity left, since no write of that entity is prepared and unpublished when a write of it
// is prepared (WriteCoordinator). It never publishes, nothing it does is seen by a read, and a failure,
// a refusal for memory included, frees all of it, so nothing of a failed write is left in any counter.
// A publication only installs what was prepared, in the order of the group, at the sequence of each
// write; every write committed is published at a position of its own, also a delete of an absent key,
// which changes no entity. It fails only at a fault point a test armed (ReachFaultPoint), for a defect,
// or when the managed heap cannot hold the payload or metadata of the tail; the write that failed and
// those after it stay unpublished, and the coordinator faults the database. While a child or a capture
// is registered (Delivery.DeliveryTail.Retains) each write is appended to the tail of the children in
// the hold that publishes it, in the order of the sequences; with none nothing is encoded.
internal sealed class WriteExecutor
{
    private readonly Arena _arena;

    private readonly RootTable _roots;

    private readonly RetiredMemory _retired;

    private readonly PositionClock _clock;

    // The leadership of this master, which makes the member mark of every state it writes (RevisionParts.MemberMarkOf).
    private readonly long _leadership;

    private readonly ChangePublisher _changes;

    private readonly DeliveryTail _delivery;

    // Places the roots that children forward and the members of a batch, under the lock of the writes alone.
    // A master holds it from its open with the starts of the most descriptors of its schema, charged to the
    // budget of the arena, so that placing a root never makes it; a child, which places none, holds none.
    private readonly BlockImport? _import;

    // The fault point a test armed, with the times it lets through first (Arm); default when none is
    // armed, which is all reaching a point loads.
    private EngineFaultPointEnum _armedPoint;

    private int _timesToLetThrough;

    // Whether a publication appended to the tail since the coordinator last
    // looked (TakeDelivered).
    private bool _delivered;

    // For the inspection of the tests (EngineDatabase.InspectHeld): the arrays of the import, which the
    // executor owns, not a connection.
    public void ReportHeld(List<HeldArray> held) => _import?.ReportHeld(held, nameof(WriteExecutor));

    public WriteExecutor(Arena arena, RootTable roots, RetiredMemory retired, PositionClock clock, ChangePublisher changes, DeliveryTail delivery,
        BlockImport? import)
    {
        _arena = arena;
        _roots = roots;
        _retired = retired;
        _clock = clock;
        _leadership = clock.Leaderships.Current;
        _changes = changes;
        _delivery = delivery;
        _import = import;
    }

    // Prepares the write (docs/design/write-path.md, "What the executor does"): Reserved with what its
    // publication installs; RefusedForMemory, with the refusal of the arena and with everything the write took
    // freed, when the memory of the arena cannot hold the entity now; KeyTaken, with everything freed, when a
    // published root of another entity holds a value the write sets or moves in a unique index, which taken
    // says. Refusals: RevisionConflict, DuplicateKey and NotFound for its condition; ValidationFailed for text
    // that is not well-formed or a value above the bound of one value comes from the guard of the root writer,
    // only for values that the validation of the core did not check; an OutOfMemoryException of the native
    // allocator passes through. Each leaves nothing of the write behind.
    public ReservationEnum TryPrepare(PendingWrite write, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken)
    {
        var table = write.Table;
        var exists = table.TryFind(write.Key, out var handle, out var replaced);

        CheckCondition(table, write.Kind, write.Key, write.Expected, exists, handle, operation: null);

        if (write.Kind == WriteKindEnum.Delete && !exists)
        {
            prepared = write.PrepareNoChange();
            refusal = null;
            taken = default;

            return ReservationEnum.Reserved;
        }

        if (write.Kind == WriteKindEnum.Delete)
        {
            return TryPrepareDelete(write, handle, replaced, out prepared, out refusal, out taken);
        }

        if (write.Update is { } input)
        {
            return TryPrepareUpdate(write, input, handle, replaced, out prepared, out refusal, out taken);
        }

        return exists
            ? TryPrepareReplace(write, handle, replaced, out prepared, out refusal, out taken)
            : TryPrepareInsert(write, out prepared, out refusal, out taken);
    }

    // Prepares a write batch (WriteCoordinator.SubmitBatchAsync) as a single write is prepared, member by
    // member in their order, each by the path of a forwarded write: its lookup and its condition, a new root
    // entry for an insert, and its root placed from the bytes it brings (Place); a delete of an absent key
    // changes nothing and has no change. Then what the publication of all the changes uses is reserved
    // together, and a value of a unique index is found on the state they leave (Entities.ChangePublisher
    // .TryReserve). The outcomes are those of TryPrepare, for the batch as a whole: Reserved; RefusedForMemory,
    // with a refusal of the batch, which names no member, when the arena cannot hold a root or the nodes of
    // an index; KeyTaken with what the reservation found, and in failing the place of the member of the
    // failing change among the members. A
    // failed condition is the refusal of TryPrepare with the place of its member among the members
    // (LatticeException.OperationIndex). Whatever ends it other than Reserved, every member has given back
    // what it took, its root and its root entry, so nothing of the batch is left.
    public ReservationEnum TryPrepareBatch(PendingWrite write, bool keepClaims, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken, out int failing)
    {
        var members = write.Members!;
        var record = write.Record;
        var changes = record.BatchChanges(members.Length);
        PreparedUpdates? updates = null;
        record.Updates = null;
        var count = 0;
        var size = 0L;

        prepared = null;
        refusal = null;
        taken = default;
        failing = 0;

        try
        {
            for (var place = 0; place < members.Length; place++)
            {
                ref readonly var member = ref members[place];
                var table = member.Table;
                var exists = table.TryFind(member.Key, out var handle, out var replaced);

                CheckCondition(table, member.Kind, member.Key, member.Expected, exists, handle, place);

                if (member.Kind == WriteKindEnum.Delete && !exists)
                {
                    continue;
                }

                if (member.Update is { } input)
                {
                    var update = PlanUpdate(table, replaced, input, place);
                    updates ??= new PreparedUpdates();
                    if (!update.Changed)
                    {
                        continue;
                    }

                    var number = RevisionParts.MemberNumber(place, members.Length);
                    updates.Add(number, _roots.Entry(handle).LastMutationSequence, table.Layout.Structure, update.Effects);
                    var root = RootValues.Place(_arena, table.Layout, handle, values: null, out var updateSize, out _, update);
                    if (root.IsNull)
                    {
                        refusal = BatchRefusalForMemory();
                        return ReservationEnum.RefusedForMemory;
                    }

                    changes[count++] = new PreparedChange(ChangeKindEnum.Replace, table, member.Key, handle, root, replaced)
                    {
                        Member = number,
                    };
                    size += updateSize;
                    continue;
                }

                var kind = member.Kind == WriteKindEnum.Delete ? ChangeKindEnum.Delete : exists ? ChangeKindEnum.Replace : ChangeKindEnum.Insert;

                if (kind == ChangeKindEnum.Insert)
                {
                    handle = _roots.Add((uint)table.EntityType.Id);
                    replaced = default;
                }

                // Written before its root is placed, so that what the change took is given back from here on.
                ref var change = ref changes[count++];

                change = new PreparedChange(kind, table, member.Key, handle, default, replaced)
                {
                    Member = RevisionParts.MemberNumber(place, members.Length),
                };

                if (kind == ChangeKindEnum.Delete)
                {
                    continue;
                }

                change.Root = Place(table, handle, member.Key, member.Root, replaces: kind == ChangeKindEnum.Replace, out var rootSize, out _);

                if (change.Root.IsNull)
                {
                    refusal = BatchRefusalForMemory();

                    return ReservationEnum.RefusedForMemory;
                }

                size += rootSize;
            }

            if (updates is not null)
            {
                UpdateReplies.Of(members)!.Pack(write.Updates.Bits);
                record.Updates = updates;
            }

            var claims = keepClaims && count > 1 ? new UniqueClaims(_changes, _arena) : null;
            var reservation = _changes.TryReserve(changes[..count], checksUnique: true, out taken, claims);

            if (reservation == ReservationEnum.Reserved)
            {
                prepared = record.SetBatch(count, size, claims);
            }
            else if (reservation == ReservationEnum.RefusedForMemory)
            {
                refusal = BatchRefusalForMemory();
            }
            else
            {
                failing = BatchMember.PlaceOf(changes[taken.Change].Member);
            }

            return reservation;
        }
        finally
        {
            if (prepared is null)
            {
                _changes.GiveBack(changes[..count]);
            }
        }
    }

    // Publishes the writes of the group in its order, the first at the sequence given and each next at the next
    // one (docs/design/write-path.md, "What the executor does"), and returns how many were published: all of
    // them, or those before the one whose publication failed, with the failure. The caller wakes the waits for
    // a position once it has released the lock (PositionClock.Wake).
    public int Publish(CommitGroup group, ulong firstSequence, out Exception? failure)
    {
        var writes = group.Writes;
        var published = 0;

        failure = null;

        try
        {
            // Each write is the publication of one position, after which the retired memory looks when
            // enough was retired (RetiredMemory.AfterWrite).
            while (published < writes.Count)
            {
                if (writes[published].Write.Failure is not null)
                {
                    // A terminal rejection occupies a receipt, never a position.
                    published++;
                    continue;
                }

                PublishOne(writes[published], firstSequence++);
                published++;
                _retired.AfterWrite();
            }
        }
        catch (Exception exception)
        {
            _delivery.DiscardUncommitted();
            failure = exception;
        }

        return published;
    }

    // Under the lock, after a publication: whether it gave the senders of the children something to look
    // at, which they are woken for after the lock (DeliveryTail.Wake); false again afterwards.
    public bool TakeDelivered()
    {
        var delivered = _delivered;

        _delivered = false;

        return delivered;
    }

    // Arms a fault point for the tests of the engine (EngineDatabase.ArmFault): it lets the given
    // number of times through, and the next one throws.
    public void Arm(EngineFaultPointEnum point, int timesToLetThrough)
    {
        _armedPoint = point;
        _timesToLetThrough = timesToLetThrough;
    }

    // The condition of a write, or of the member of a batch at the place given, against what its lookup found
    // (docs/design/write-path.md, "What the executor does"): an expected revision or version, then that an insert finds no
    // entity and a replace finds one. Inlined into each preparation, so that a single write makes the calls it
    // made before batches.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckCondition(EntityTable table, WriteKindEnum kind, in EntityKey key, ExpectedState? expected, bool exists, RootHandle handle, int? operation)
    {
        if (expected is { } state)
        {
            if (!exists || !state.Holds(StateOf(handle)))
            {
                throw new LatticeException(LatticeErrorEnum.RevisionConflict, $"{table.EntityType.Name} '{key}' has another revision or no longer exists.")
                {
                    OperationIndex = operation,
                };
            }
        }
        else if (kind == WriteKindEnum.Insert && exists)
        {
            throw new LatticeException(LatticeErrorEnum.DuplicateKey, $"{table.EntityType.Name} '{key}' already exists.")
            {
                OperationIndex = operation,
            };
        }
        else if (!exists && kind is WriteKindEnum.Replace or WriteKindEnum.Update)
        {
            throw new LatticeException(LatticeErrorEnum.NotFound, $"{table.EntityType.Name} '{key}' does not exist.")
            {
                OperationIndex = operation,
            };
        }
    }

    // The refusal of a write batch that the arena cannot hold: of the batch as a whole, so it names no member.
    private static LatticeException BatchRefusalForMemory() =>
        new(LatticeErrorEnum.WriteRejected, "The memory budget of the database cannot hold the write batch; nothing of it was written.")
        {
            Limit = LatticeLimitEnum.Memory,
        };

    private RevisionParts StateOf(RootHandle handle)
    {
        ref var entry = ref _roots.Entry(handle);

        return new RevisionParts(_clock.History, entry.LastMutationSequence, entry.MemberMark);
    }

    // The change of each preparation is written into the record of the write where it lies (WriteChange),
    // with the root of the entity its lookup found, which a replace and a delete replace, reserved from
    // there as the one change of its publication, and is the write's once reserved (Set).
    //
    // RefusedForMemory, with the refusal, when the arena cannot hold the nodes the indexes need for the
    // delete; a delete sets no value, so no value of it is taken.
    private ReservationEnum TryPrepareDelete(PendingWrite write, RootHandle handle, ArenaAddress replaced, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken)
    {
        var record = write.Record;
        var reservation = _changes.TryReserve(MemoryMarshal.CreateSpan(ref record.WriteChange(ChangeKindEnum.Delete, write.Table, write.Key, handle, default, replaced), 1), checksUnique: true, out taken);

        if (reservation != ReservationEnum.Reserved)
        {
            prepared = null;
            refusal = RootWriter.RefusalForMemory(write.Table.Layout);

            return reservation;
        }

        prepared = record.Set(0);
        refusal = null;

        return reservation;
    }

    // Safe by its structure: until the place in the retired list is reserved, one catch frees the new
    // root when an exception passes.
    private ReservationEnum TryPrepareReplace(PendingWrite write, RootHandle handle, ArenaAddress replaced, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken)
    {
        var table = write.Table;
        ArenaAddress root;
        long size;

        if (write.Forwarded is { } forwarded)
        {
            root = Place(table, handle, write.Key, forwarded.Root, replaces: true, out size, out refusal);
        }
        else
        {
            var values = write.Values!;

            table.KeepStoredKey(handle, values);
            root = RootValues.Place(_arena, table.Layout, handle, values, out size, out refusal);
        }

        return ReserveReplacement(write, handle, replaced, root, size, ref refusal, out prepared, out taken);
    }

    private ReservationEnum TryPrepareUpdate(PendingWrite write, UpdateInput input, RootHandle handle,
        ArenaAddress replaced, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken)
    {
        var update = PlanUpdate(write.Table, replaced, input);
        var updates = new PreparedUpdates();
        write.Record.Updates = updates;
        input.Outcome.PreparedBits.CopyTo(write.Updates.Bits);

        if (!update.Changed)
        {
            prepared = write.PrepareNoChange();
            refusal = null;
            taken = default;
            return ReservationEnum.Reserved;
        }

        updates.Add(0, _roots.Entry(handle).LastMutationSequence, write.Table.Layout.Structure, update.Effects);
        var root = RootValues.Place(_arena, write.Table.Layout, handle, values: null, out var size, out refusal, update);
        return ReserveReplacement(write, handle, replaced, root, size, ref refusal, out prepared, out taken);
    }

    private RootUpdate PlanUpdate(EntityTable table, ArenaAddress replaced, UpdateInput input, int? operation = null)
    {
        try
        {
            var update = new RootUpdate(_arena, table.Layout, replaced, input.Commands);
            // The command results can see these bits only after the submission's task succeeds.
            // If the coordinator retries admission it replaces them with those of the last attempt.
            input.Outcome.SetBits(update.Bits);
            return update;
        }
        catch (LatticeException exception) when (operation.HasValue)
        {
            throw new LatticeException(exception.Error, exception.Message, exception)
            {
                OperationIndex = operation,
            };
        }
    }

    private ReservationEnum ReserveReplacement(PendingWrite write, RootHandle handle, ArenaAddress replaced,
        ArenaAddress root, long size, ref LatticeException? refusal, out PreparedWrite? prepared, out TakenValue taken)
    {
        var table = write.Table;
        if (root.IsNull)
        {
            prepared = null;
            taken = default;

            return ReservationEnum.RefusedForMemory;
        }

        PreparedWrite record;
        ReservationEnum reservation;

        try
        {
            record = write.Record;
            reservation = _changes.TryReserve(MemoryMarshal.CreateSpan(ref record.WriteChange(ChangeKindEnum.Replace, table, write.Key, handle, root, replaced), 1), checksUnique: true, out taken);
        }
        catch
        {
            RootStorage.Free(_arena, table.Layout, root);
            throw;
        }

        if (reservation != ReservationEnum.Reserved)
        {
            RootStorage.Free(_arena, table.Layout, root);
            refusal = reservation == ReservationEnum.RefusedForMemory ? RootWriter.RefusalForMemory(table.Layout) : null;
            prepared = null;

            return reservation;
        }

        prepared = record.Set(size);

        return reservation;
    }

    // Safe by its structure: from the new root entry to the reservation of the room in the index, one
    // finally gives back whatever was taken when the preparation does not end prepared, the new root if
    // it was written and the entry, to which no index maps a key.
    private ReservationEnum TryPrepareInsert(PendingWrite write, out PreparedWrite? prepared, out LatticeException? refusal, out TakenValue taken)
    {
        var table = write.Table;
        var layout = table.Layout;
        var handle = _roots.Add((uint)table.EntityType.Id);
        var root = default(ArenaAddress);

        prepared = null;
        taken = default;

        try
        {
            long size;

            root = write.Forwarded is { } forwarded
                ? Place(table, handle, write.Key, forwarded.Root, replaces: false, out size, out refusal)
                : RootValues.Place(_arena, table.Layout, handle, write.Values!, out size, out refusal);

            if (root.IsNull)
            {
                return ReservationEnum.RefusedForMemory;
            }

            var record = write.Record;
            var reservation = _changes.TryReserve(MemoryMarshal.CreateSpan(ref record.WriteChange(ChangeKindEnum.Insert, table, write.Key, handle, root, default), 1), checksUnique: true, out taken);

            if (reservation == ReservationEnum.RefusedForMemory)
            {
                refusal = RootWriter.RefusalForMemory(layout);
            }
            else if (reservation == ReservationEnum.Reserved)
            {
                prepared = record.Set(size);
            }

            return reservation;
        }
        finally
        {
            if (prepared is null)
            {
                if (!root.IsNull)
                {
                    RootStorage.Free(_arena, layout, root);
                }

                _roots.Release(handle);
            }
        }
    }

    // Places the root a child forwarded, or a member of a write batch brings, for the lifetime the handle
    // names (docs/design/write-path.md, "What the executor does"), in prepared blocks, with the bytes of the slots it takes as the import counts them: the root block, every block
    // of its values out of line and every entry of the text table it adds, as Encode counts them for the
    // same write of values. For a replace, a key of another spelling than the stored one is written again
    // with the stored spelling (Respell), and the size is then what Encode counts for that root, not what
    // the import counted: the placed root is freed, a text entry it added is freed with it as its count
    // reaches zero (Storage.Text.TextTable.Release), and Encode adds that entry again and counts it. The
    // null address, with the refusal, when the arena has no room for the entity; then nothing of it is
    // left allocated.
    private ArenaAddress Place(EntityTable table, RootHandle handle, in EntityKey key, in ReadOnlySequence<byte> bytes,
        bool replaces, out long size, out LatticeException? refusal)
    {
        var layout = table.Layout;
        var import = _import!;
        var reader = new SequenceReader<byte>(bytes);
        var received = import.Check(ref reader, layout);

        refusal = null;

        if (replaces && KeepsAnotherSpelling(table, handle, key))
        {
            return Respell(table, handle, import.Place(received, handle, out _), out size, out refusal);
        }

        var root = import.Place(received, handle, out size);

        if (root.IsNull)
        {
            refusal = RootWriter.RefusalForMemory(layout);
        }

        return root;
    }

    // A batch captured the key and its root together. A forwarded write
    // checked their exact agreement before submission. Use that key directly
    // so comparing spellings never decodes another copy of a long text.
    private bool KeepsAnotherSpelling(EntityTable table, RootHandle handle, in EntityKey key)
    {
        var fields = table.EntityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (field.Declaration.TextComparison is not { IgnoresCase: true })
            {
                continue;
            }

            var stored = new RootReader(_arena, table.Layout, _roots.Entry(handle).Root);
            var given = key.Text ?? key.Composite.Part(index).Text!;
            if (!ValueComparer.SameText(stored.ReadText(field), given))
            {
                return true;
            }
        }

        return false;
    }

    // Writes the placed root again from its values with the key as the entity stores it, and frees the
    // placed one; the null address with the refusal when the arena has no room for either.
    private ArenaAddress Respell(EntityTable table, RootHandle handle, ArenaAddress placed, out long size, out LatticeException? refusal)
    {
        var layout = table.Layout;

        if (placed.IsNull)
        {
            refusal = RootWriter.RefusalForMemory(layout);
            size = 0;

            return default;
        }

        var values = new object?[table.EntityType.FieldsByOrdinal.Length];

        try
        {
            RootValues.Read(new RootReader(_arena, layout, placed), table.EntityType, values);
        }
        finally
        {
            RootStorage.Free(_arena, layout, placed);
        }

        table.KeepStoredKey(handle, values);

        return RootValues.Place(_arena, table.Layout, handle, values, out size, out refusal);
    }

    // The publication of one write (docs/design/write-path.md, "What the executor does"), with the fault points
    // of the tests, and its transaction for the children while one is registered: encoded before the stores, so
    // that a failure to hold it leaves the write unpublished, and appended after them.
    private void PublishOne(PreparedWrite prepared, ulong sequence)
    {
        ReachFaultPoint(EngineFaultPointEnum.BeforePublication);

        var write = prepared.Write;
        var delivers = _delivery.Retains;

        if (delivers)
        {
            Deliver(prepared, sequence);
        }

        var changes = prepared.Changes;

        _changes.PublishBeforePosition(changes, sequence, _leadership);

        // The fault point inside the publication lies after the stores before the position, which a delete
        // of an absent key, with no change, does not make.
        if (!changes.IsEmpty)
        {
            ReachFaultPoint(EngineFaultPointEnum.DuringPublication);
        }

        // Index removal and retirement after the position count towards delivery age.
        var publishedAt = delivers ? _delivery.PublicationTimestamp() : 0;
        _changes.PublishPositionAndAfter(changes, sequence, publishesPosition: true);

        // The reply of a write a child forwarded, before its transaction is appended, so that the child
        // takes the reply first (Delivery.RecordedReplies). Its roots are in the arena now, so what the
        // request charged is released before its reply can be sent. That it lets go of its connection first shows
        // nowhere: both fall into one hold of the lock of the writes, before the mark of a fault or the end of the
        // barrier, and a connection finishes only after one of the two.
        if (write.Forwarded is { } forwarded)
        {
            forwarded.ReleaseInput();
            var result = new LatticeWriteResult(_clock.At(sequence), prepared.ChangesEntity).WithOperation(write.OperationId);
            forwarded.Replies.Succeed(forwarded.CorrelationId, forwarded.ReplyCharge, result, write.Updates);
        }

        if (delivers)
        {
            _delivery.Commit(publishedAt);
            _delivered = true;
        }
    }

    // The transaction of the write for the children, written into the tail and appended by Commit (see
    // the class).
    private void Deliver(PreparedWrite prepared, ulong sequence)
    {
        if (!prepared.ChangesEntity)
        {
            TransactionEncoder.Unchanged(_delivery, sequence);
        }
        else
        {
            TransactionEncoder.Write(_delivery, sequence, _leadership, prepared.Changes, _arena, prepared.Updates);
        }
    }

    // Reaching a fault point: nothing unless a test armed this point; then the times it lets
    // through go on, and the next one throws, once.
    private void ReachFaultPoint(EngineFaultPointEnum point)
    {
        if (_armedPoint != point)
        {
            return;
        }

        if (_timesToLetThrough > 0)
        {
            _timesToLetThrough--;

            return;
        }

        _armedPoint = default;

        throw new InvalidOperationException($"The fault point {point}, armed by a test of the engine, failed this publication.");
    }
}
