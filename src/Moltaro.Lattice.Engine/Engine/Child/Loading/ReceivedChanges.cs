using System.Buffers;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Roots.Edits;

namespace Moltaro.Lattice.Engine.Child.Loading;

// What a child does with the states of keys it receives from its master: the roots of its load and the
// effects of the transactions of its stream, by one rule (docs/decisions/replication-and-hosting.md,
// "Initial capture and readiness handoff"):
//
//   A state of a key at sequence s is skipped when the child holds that key with a last mutation not
//   earlier than s; otherwise a Write inserts or replaces, and a Delete removes the key if it is held.
//
// docs/design/milestone-1-engine-contract.md, "Applying what a child receives", says why the rule ends
// every key at its state at the readiness position, and walks through the preparation, each key once, the
// publication, the unique indexes, memory and the estimate of a transaction.
//
// One changing thread: the arena of a child, as of a master, is changed only by whoever holds the lock
// of the writes. A root of the load (Place) and a transaction of the stream (Apply) are prepared and
// published under the child's lock of the writes, as a write is, by the publisher of the write path
// (Entities.ChangePublisher); no second way of changing an arena is built, and no persistence step runs.
// The lock is held for synchronous work in memory, never across a receive. Each of them passes the
// barrier of the close, as a write does, so a close frees the arena only once no placement and no
// application is in progress, and one after the close is refused with ObjectDisposedException.
//
// What it guarantees. A transaction is applied whole or not at all: nothing is published until every
// change is prepared and reserved, and a failure gives back every change prepared since (GiveBack). It is
// published with the sequence of the master as its stamp, so the revision of every entity on the child is
// its revision on the master, and in the three steps of every publication, so a read never returns a
// state at a position at which the master did not have it. Once the first step has begun nothing can fail
// but a defect, which marks the instance faulted at once, under the lock (Lifecycle.InstanceLifecycle.TryFault),
// so that reads, writes and State see it together. A transaction
// that would give a value of a unique index a second owner stops the child before anything of it is
// published, and nothing is repaired. Each attempt reserves the estimate of a write unit, and the list of
// the prepared changes and the set of the keys are charged as docs/design/storage-and-maintenance.md, "The
// memory budget", says.
internal sealed class ReceivedChanges
{
    private readonly Arena _arena;

    private readonly RootTable _roots;

    private readonly RetiredMemory _retired;

    private readonly PositionClock _clock;

    private readonly ReadEpochs _epochs;

    // Publishes what the child applies with the stores of the write path; it holds no state of its own.
    private readonly ChangePublisher _publisher;

    private readonly EntityTables _tables;

    private readonly Lock _writes;

    private readonly CloseBarrier _barrier;

    // Checks and places the roots received; null from the end of a connection until the next attempt.
    private BlockImport? _import;

    // The rest of the fault of the instance (EngineDatabase.Fault), after the lock under which the mark was
    // set, when a live transaction diverges or a publication fails.
    private readonly Action _fault;

    private readonly Action<int, uint, Arena, RootTable>? _beforeRootListGrowth;
    private readonly Action? _beforeScratchAllocation;

    // The changes prepared and not published yet, in the order they were received: not reserved while the
    // effects of their transaction are prepared, and reserved together once every one is (TryReserve).
    private List<PreparedChange>? _prepared = [];

    // The keys the effects named since the last Publish, prepared or skipped
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Each key once"), as the
    // comparison of their entity types tells them apart (Entities.EntityComparer). Both scratch fields are null
    // between attempts after oversized scratch was discarded.
    private TransactionKeys? _keys;

    // For the tests of the engine: the two scratch fields, null between attempts after oversized scratch was
    // discarded.
    internal List<PreparedChange>? Prepared => _prepared;

    internal TransactionKeys? Keys => _keys;

    // The states the rule skipped since the last Publish.
    private int _skipped;

    // The states of keys published, and those the rule skipped, since the instance opened, counted when
    // their transaction or root is published: a Delete of a key the child does not hold counts as
    // skipped. For the report of a catch-up (Following.Follower); written and read by the one thread that
    // applies.
    public long AppliedStates { get; private set; }

    public long SkippedStates { get; private set; }

    // Set, with the mark of the fault in the lifecycle, after a checked live divergence or a failure during
    // publication. The rest of the fault runs once the holder leaves the lock of the writes.
    private bool _needsFault;

    private MissingUpdateTargets? _missingUpdates;

    // Whether a change received is checked against the unique indexes: from the position the child becomes
    // ready at on (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Unique indexes").
    private bool _checksUnique;
    private readonly Action<uint>? _beforePreparationMember;

    public ReceivedChanges(
        Arena arena,
        RootTable roots,
        RetiredMemory retired,
        PositionClock clock,
        ReadEpochs epochs,
        EntityTables tables,
        ChangePublisher publisher,
        Lock writes,
        CloseBarrier barrier,
        Action fault,
        Action<int, uint, Arena, RootTable>? beforeRootListGrowth = null,
        Action? beforeScratchAllocation = null,
        Action<uint>? beforePreparationMember = null)
    {
        _arena = arena;
        _roots = roots;
        _retired = retired;
        _clock = clock;
        _epochs = epochs;
        _publisher = publisher;
        _tables = tables;
        _writes = writes;
        _barrier = barrier;
        _fault = fault;
        _beforeRootListGrowth = beforeRootListGrowth;
        _beforeScratchAllocation = beforeScratchAllocation;
        _beforePreparationMember = beforePreparationMember;
        _import = new BlockImport(arena);
        _keys = new TransactionKeys(0, arena.Budget);
        publisher.DeferIndexes();
    }

    // For the inspection of the tests (EngineDatabase.InspectHeld), between two applications: the list of
    // the prepared changes, the set of the keys named and the arrays of the import.
    public void ReportHeld(List<HeldArray> held)
    {
        if (_prepared is { Capacity: > 0 } prepared)
        {
            held.Add(new HeldArray(nameof(ReceivedChanges), typeof(PreparedChange), prepared.Capacity));
        }

        _keys?.ReportHeld(held);
        _import?.ReportHeld(held);
    }

    // Places and publishes a root of the load of the entity type of the table, whose last mutation is given and
    // whose rest the input holds, from its layout version on (RootPlacement), by the rule of a write refused
    // for memory (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Memory"). The
    // roots received before it are counted for the reason of a root that cannot be held.
    public void Place(EntityTable table, ulong lastMutation, uint memberMark, SequenceReader<byte> rest, ulong received)
    {
        using var scope = _barrier.Enter();

        try
        {
            if (PlaceAttempt(table, lastMutation, memberMark, rest, topsUp: true) is null)
            {
                return;
            }

            FreeRetiredAndGiveBackReserves();

            if (PlaceAttempt(table, lastMutation, memberMark, rest, topsUp: false) is not { } limit)
            {
                return;
            }

            if (limit == LatticeLimitEnum.RootSlots)
            {
                throw new BudgetRefusedException(limit);
            }

            throw BudgetRefusedException.Explained(
                $"The memory limit of this child cannot hold the database of its master: a root of {table.EntityType.Name} of {rest.Remaining} bytes does not fit beside the {received} roots received before it.");
        }
        catch
        {
            // After the lock, which TryPlace takes and leaves: the fault was marked under it.
            if (_needsFault)
            {
                _fault();
            }

            throw;
        }
    }

    // At the position the child becomes ready at, before it is ready, once every transaction up to it is
    // applied: builds the secondary indexes, which the load and the catch-up did not keep, from the roots the
    // child holds, under the lock of the writes (Entities.ChangePublisher.BuildIndexes). A value of a unique
    // index held twice is a protocol failure, ValidationFailed, which fails the open with Unavailable; nothing
    // is repaired. From then on every change received keeps the indexes and is checked
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Unique indexes").
    public void BuildIndexes()
    {
        using (_barrier.Enter())
        {
            lock (_writes)
            {
                if (_missingUpdates is { Count: > 0 } missing)
                {
                    throw Protocol.Invalid($"The child reached readiness with {missing.Count} missing update targets without a Delete.");
                }

                _missingUpdates = null;
                _publisher.BuildIndexes();
                _checksUnique = true;
            }
        }
    }

    // An unsuccessful load has no follower left to use the catch-up buffer.
    public void DropMissingUpdates()
    {
        lock (_writes)
        {
            _missingUpdates = null;
        }
    }

    // The end of the load: the capture start S becomes the sequence of the child (RootPlacement.End).
    public void EndLoad(ulong captureStart)
    {
        using (_barrier.Enter())
        {
            lock (_writes)
            {
                _clock.Publish(captureStart);
            }
        }
    }

    // Applies one transaction whole, by the rule of a write refused for memory
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Memory").
    public void Apply(ulong sequence, ReadOnlySequence<byte> effects, uint effectCount, CancellationToken cancellationToken) =>
        Apply(sequence, effects, effectCount, ready: false, retry: false, cancellationToken);

    // Applies one transaction: before Ready by the rule of a write refused for memory, Unavailable when it
    // cannot be held; once Ready by one attempt, which returns the limit that refused it, null when it was
    // applied (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Memory"). A retry
    // frees what is retired and gives back the reserves before it.
    public LatticeLimitEnum? Apply(ulong sequence, ReadOnlySequence<byte> effects, uint effectCount, bool ready, bool retry, CancellationToken cancellationToken)
    {
        using var scope = _barrier.Enter();

        try
        {
            if (ready)
            {
                return ApplyOnce(sequence, effects, effectCount, retry);
            }

            if (ApplyAttempt(sequence, effects, effectCount, topsUp: true) is null)
            {
                return null;
            }

            lock (_writes)
            {
                CheckFault();
                _retired.Drain();
            }

            if (ApplyAttempt(sequence, effects, effectCount, topsUp: true) is null)
            {
                return null;
            }

            var epoch = EpochToWaitFor();
            if (epoch != 0)
            {
                _retired.RunWaitSwitch();
                _epochs.WaitForReadsBefore(epoch, stopOnFault: false, cancellationToken);
            }

            FreeRetiredAndGiveBackReserves();

            if (ApplyAttempt(sequence, effects, effectCount, topsUp: false) is null)
            {
                return null;
            }

            throw BudgetRefusedException.Explained($"The memory limit of this child cannot hold the transaction {sequence} of its master.");
        }
        catch
        {
            // After the lock, which TryApply takes and leaves: the fault was marked under it.
            if (_needsFault)
            {
                _fault();
            }

            throw;
        }
    }

    // One attempt of a Ready child (docs/design/milestone-1-engine-contract.md, "Applying what a child
    // receives", "Memory"): a retry first frees what is retired and gives back the reserves, and tops nothing
    // up. A refusal while reads hold retired memory runs the wait switch of the tests, since the follower now
    // waits for memory to be freed.
    private LatticeLimitEnum? ApplyOnce(ulong sequence, ReadOnlySequence<byte> effects, uint effectCount, bool retry)
    {
        if (retry)
        {
            FreeRetiredAndGiveBackReserves();
        }

        var pressure = ApplyAttempt(sequence, effects, effectCount, topsUp: !retry);
        if (pressure is not null && EpochToWaitFor() != 0)
        {
            _retired.RunWaitSwitch();
        }

        return pressure;
    }

    // Before Ready, for a frame that the memory did not hold: gives back what the load can do without, before the frame is
    // tried once more, as before the last attempt of a change.
    public void MakeRoom()
    {
        using (_barrier.Enter())
        {
            FreeRetiredAndGiveBackReserves();
        }
    }

    // Takes the lock of the writes: frees what is retired and gives back the reserves, before an attempt
    // that tops nothing up.
    private void FreeRetiredAndGiveBackReserves()
    {
        lock (_writes)
        {
            CheckFault();
            _retired.Drain();
            _publisher.GiveBackReserves();
        }
    }

    // The epoch below which the reads still inside could reach retired memory, taken under the lock of the
    // writes, or 0 when none can. When there is one, the caller runs the wait switch of the tests next,
    // outside the lock.
    private long EpochToWaitFor()
    {
        lock (_writes)
        {
            CheckFault();
            return _retired.ReadsToWaitFor();
        }
    }

    // Under the writes lock. A retry or a fresh transaction can have waited
    // behind a maintenance failure. Even draining the retired queue is unsafe.
    private void CheckFault()
    {
        if (_epochs.Lifecycle.Read().IsFaulted)
        {
            throw InstanceLifecycle.FaultedRefusal();
        }
    }

    // One attempt with its estimate (docs/design/milestone-1-engine-contract.md, "Applying what a child
    // receives", "The estimate of a transaction").
    private LatticeLimitEnum? ApplyAttempt(ulong sequence, ReadOnlySequence<byte> effects, uint effectCount, bool topsUp)
    {
        var estimate = BatchInputCharge.UnitBytes(effectCount);
        if (!_arena.Budget.TryReserve(estimate))
        {
            return LatticeLimitEnum.Memory;
        }

        try
        {
            return TryApply(sequence, effects, effectCount, topsUp) ? null : LatticeLimitEnum.Memory;
        }
        catch (BudgetRefusedException exception) when (!_needsFault)
        {
            return exception.Limit;
        }
        finally
        {
            _arena.Budget.Release(estimate);
        }
    }

    // One attempt to place a root: null when it is placed or skipped, otherwise the limit that refused it, the arena or
    // the budget at the growth of an array.
    private LatticeLimitEnum? PlaceAttempt(EntityTable table, ulong lastMutation, uint memberMark, SequenceReader<byte> rest, bool topsUp)
    {
        try
        {
            return TryPlace(table, lastMutation, memberMark, rest, topsUp) ? null : LatticeLimitEnum.Memory;
        }
        catch (BudgetRefusedException exception) when (!_needsFault)
        {
            return exception.Limit;
        }
    }

    // Under the lock of the writes, which it takes: places the root and publishes it, or skips it by the rule,
    // and tops the standing reserves of the indexes up before its publication when topsUp is true
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Memory"). False when the
    // arena refused it, with nothing of it left. The reader is a copy, so that every try reads the root from
    // its start.
    private bool TryPlace(EntityTable table, ulong lastMutation, uint memberMark, SequenceReader<byte> rest, bool topsUp)
    {
        lock (_writes)
        {
            CheckFault();
            PrepareScratch();

            try
            {
                if (!TryPrepareWrite(table, lastMutation, memberMark, ref rest) || !TryReserve())
                {
                    GiveBack();

                    return false;
                }
            }
            catch (RetirementInvariantException)
            {
                FaultRetirement();
                throw;
            }
            catch
            {
                GiveBack();
                throw;
            }

            Publish(lastMutation, publishesPosition: false, topsUp);

            return true;
        }
    }

    // Under the lock of the writes: prepares every effect of the transaction and publishes them, or none of
    // them, and tops the standing reserves of the indexes up once all are prepared when topsUp is true (see
    // the class, "Memory"). False when the arena refused one, with nothing of the transaction left.
    private bool TryApply(ulong sequence, ReadOnlySequence<byte> effects, uint effectCount, bool topsUp)
    {
        lock (_writes)
        {
            CheckFault();
            PrepareScratch();

            var reader = new SequenceReader<byte>(effects);
            string? divergence = null;
            var effect = 0u;

            try
            {
                while (!reader.End)
                {
                    if (!TryPrepareEffect(ref reader, sequence, ++effect, ref divergence))
                    {
                        GiveBack();

                        return false;
                    }
                }

                // The number of the effects reserved for is the one the header states
                // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "The estimate
                // of a transaction").
                if (effect != effectCount)
                {
                    throw Protocol.Invalid($"The transaction {sequence} states {effectCount} effects and carries {effect}.");
                }

                if (divergence is not null)
                {
                    // The whole body was valid. A malformed suffix would have
                    // left through the protocol path before faulting the node.
                    _needsFault = true;
                    _epochs.Lifecycle.TryFault();
                    throw new LatticeException(LatticeErrorEnum.Unavailable, divergence);
                }

                _missingUpdates?.Reserve();
                if (!TryReserve())
                {
                    GiveBack();

                    return false;
                }
            }
            catch (RetirementInvariantException)
            {
                FaultRetirement();
                throw;
            }
            catch
            {
                GiveBack();
                throw;
            }

            Publish(sequence, publishesPosition: true, topsUp);

            return true;
        }
    }

    // Prepares the next effect of the transaction (Replication.Transactions.TransactionFormat): false when
    // the arena refused it. Each effect is of an entity type the engine stores, and the root of a Write
    // carries the sequence of its transaction as its last mutation, which is the stamp of its publication.
    private bool TryPrepareEffect(ref SequenceReader<byte> reader, ulong sequence, uint effect, ref string? divergence)
    {
        switch (TransactionFormat.ReadEffect(ref reader, sequence, out var typeId, out var lastMutation, out var memberMark, out var root))
        {
            case EffectKindEnum.Write:
                _beforePreparationMember?.Invoke(effect);
                var written = TableOf(typeId, sequence);

                if (lastMutation != sequence)
                {
                    throw Protocol.Invalid($"A Write of the transaction {sequence} carries a root of {written.EntityType.Name} whose last mutation is {lastMutation}.");
                }

                return TryPrepareWrite(written, sequence, memberMark, ref root, validateOnly: divergence is not null);

            case EffectKindEnum.Update:
                _beforePreparationMember?.Invoke(effect);
                return TryPrepareUpdate(TableOf(typeId, sequence), sequence, lastMutation, memberMark, ref root, ref divergence);

            case EffectKindEnum.Delete:
                _beforePreparationMember?.Invoke(effect);
                var deleted = TableOf(typeId, sequence);
                var key = deleted.Keys.ReadKey(ref reader);

                return TryPrepareDelete(deleted, key, sequence, validateOnly: divergence is not null);

            default:
                // An Unchanged changes no entity.
                return true;
        }
    }

    // The table of an entity type the engine stores.
    private EntityTable TableOf(uint typeId, ulong sequence) =>
        _tables.TryGetStored(typeId, out var table)
            ? table
            : throw Protocol.Invalid($"The transaction {sequence} names the entity type {typeId}, which the schema of the child does not store.");

    // Under the lock of the writes: checks the root of the entity type of the table that the rest of the
    // input holds, from its layout version on, whose last mutation is given, and prepares its state by
    // the rule (see the class), without reserving anything for it yet. True when it is prepared or skipped;
    // false when the arena refused its root, with nothing of it taken. ValidationFailed for a root that is
    // not valid and for a key an earlier effect of the same transaction names, prepared or skipped. The
    // changes prepared since the last Publish are the caller's to give back.
    private bool TryPrepareWrite(EntityTable table, ulong lastMutation, uint memberMark, ref SequenceReader<byte> rest, bool validateOnly = false)
    {
        var layout = table.Layout;
        var received = _import!.Check(ref rest, layout);
        var key = KeyOf(table, received);

        NameOnce(table, key);
        if (validateOnly)
        {
            _import.CheckSkippedCollections(received);
            return true;
        }

        var held = table.TryFind(key, out var handle, out var replaced);

        if (held && _roots.Entry(handle).LastMutationSequence >= lastMutation)
        {
            _import.CheckSkippedCollections(received);
            _skipped++;

            return true;
        }

        // Once the root takes storage, recording the change for rollback must not allocate.
        var prepared = _prepared!;
        var preparedCount = prepared.Count;
        if (preparedCount == prepared.Capacity)
        {
            _beforeRootListGrowth?.Invoke(preparedCount, memberMark, _arena, _roots);
            _arena.Budget.EnsureCapacity(prepared, preparedCount + 1);
        }

        // A new lifetime for a key the child does not hold; the lifetime of the entity for one it holds.
        var inserts = !held;

        if (inserts)
        {
            handle = _roots.Add((uint)table.EntityType.Id);
        }

        ArenaAddress root;

        // The root entry of an insert is not in the list of the prepared changes yet, which the caller gives
        // back, so it is released here.
        try
        {
            root = _import.Place(received, handle, out _);
        }
        catch
        {
            ReleaseHandle(inserts, handle);
            throw;
        }

        if (root.IsNull)
        {
            ReleaseHandle(inserts, handle);

            return false;
        }

        prepared.Add(new PreparedChange(inserts ? ChangeKindEnum.Insert : ChangeKindEnum.Replace, table, key, handle, root, replaced) { Member = memberMark });

        return true;
    }

    private bool TryPrepareUpdate(EntityTable table, ulong sequence, ulong predecessor, uint memberMark,
        ref SequenceReader<byte> body, ref string? divergence)
    {
        var key = table.Keys.ReadKey(ref body);
        var commands = UpdateCommands.ReadEffect(table.Layout, ref body);
        return TryPrepareUpdate(table, sequence, predecessor, memberMark, key, commands, ref divergence);
    }

    private bool TryPrepareUpdate(EntityTable table, ulong sequence, ulong predecessor, uint memberMark,
        in EntityKey key, ResolvedCommand[] commands, ref string? divergence)
    {
        NameOnce(table, key);
        if (divergence is not null)
        {
            return true;
        }

        var held = table.TryFind(key, out var handle, out var replaced);
        var mutation = held ? _roots.Entry(handle).LastMutationSequence : 0;
        if (!_checksUnique)
        {
            if (!held)
            {
                (_missingUpdates ??= new MissingUpdateTargets(_arena.MemoryLimit)).Add(table, key);
                _skipped++;
                return true;
            }

            if (mutation >= sequence)
            {
                _skipped++;
                return true;
            }
        }

        if (mutation != predecessor)
        {
            Diverge(ref divergence, $"An Update of {table.EntityType.Name} '{key}' at {sequence} requires predecessor {predecessor}, but this child holds {mutation}.");
            return true;
        }

        RootUpdate plan;
        try
        {
            plan = new RootUpdate(_arena, table.Layout, replaced, commands.AsSpan());
        }
        catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.UpdateTargetMissing or LatticeErrorEnum.ValidationFailed)
        {
            Diverge(ref divergence, $"An Update of {table.EntityType.Name} '{key}' at {sequence} contradicts its predecessor. {exception.Message}");
            return true;
        }

        var prepared = _prepared!;
        _arena.Budget.EnsureCapacity(prepared, prepared.Count + 1);
        var root = RootValues.Place(_arena, table.Layout, handle, values: null, out _, out _, plan);
        if (root.IsNull)
        {
            return false;
        }

        prepared.Add(new PreparedChange(ChangeKindEnum.Replace, table, key, handle, root, replaced) { Member = memberMark });
        return true;
    }

    private void Diverge(ref string? divergence, string reason)
    {
        if (!_checksUnique)
        {
            throw Protocol.Invalid(reason);
        }

        divergence = reason;
    }

    // Under the lock of the writes: prepares the delete of the key at the sequence by the rule (see the
    // class); nothing when the child does not hold the key, or holds a state not earlier than the delete.
    // ValidationFailed for a key an earlier effect of the same transaction names, prepared or skipped.
    private bool TryPrepareDelete(EntityTable table, in EntityKey key, ulong sequence, bool validateOnly)
    {
        NameOnce(table, key);
        if (validateOnly)
        {
            return true;
        }

        _missingUpdates?.Delete(table, key);
        if (!table.TryFind(key, out var handle, out var replaced) || _roots.Entry(handle).LastMutationSequence >= sequence)
        {
            _skipped++;

            return true;
        }

        var prepared = _prepared!;
        _arena.Budget.EnsureCapacity(prepared, prepared.Count + 1);
        prepared.Add(new PreparedChange(ChangeKindEnum.Delete, table, key, handle, default, replaced));

        return true;
    }

    // Under the lock of the writes, once every change of a transaction or the root of the load is prepared:
    // reserves what their publication needs, together, and checks their values of the unique indexes on the
    // state they leave once the child does (docs/design/milestone-1-engine-contract.md, "Applying what a child
    // receives", "Unique indexes"). False when the arena cannot hold the nodes; ValidationFailed for a value a
    // change would give a second owner. Nothing is reserved then, and the changes are the caller's to give
    // back.
    private bool TryReserve()
    {
        var changes = CollectionsMarshal.AsSpan(_prepared);
        var reservation = _publisher.TryReserve(changes, _checksUnique, out var taken);

        if (reservation == ReservationEnum.Reserved)
        {
            return true;
        }

        if (reservation == ReservationEnum.RefusedForMemory)
        {
            return false;
        }

        var failing = changes[taken.Change];

        throw Taken(failing.Table, failing.Key, taken.Index);
    }

    // Under the lock of the writes: publishes every change prepared, in the three steps of a publication, each
    // with the stamp given, which becomes the position of the child unless they are a root of a load
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Publication"). Then what
    // is retired is freed as after a write, by this thread.
    private void Publish(ulong stamp, bool publishesPosition, bool topsUp)
    {
        try
        {
            var changes = CollectionsMarshal.AsSpan(_prepared);
            if (topsUp)
            {
                _publisher.TopUp(changes);
            }

            _publisher.PublishBeforePosition(changes, stamp, leadership: 0);
            _publisher.PublishPositionAndAfter(changes, stamp, publishesPosition);
            _missingUpdates?.Commit();
        }
        catch (RetirementInvariantException)
        {
            FaultRetirement();
            throw;
        }
        catch
        {
            _needsFault = true;
            _epochs.Lifecycle.TryFault();
            _publisher.OfferFaultSwitch();
            throw;
        }

        AppliedStates += _prepared!.Count;
        SkippedStates += _skipped;
        EndAttempt();
        _retired.AfterWrite();
    }

    // A replacement may be visible even when reservation failed during preparation.
    // Leave its storage to close and end the connection after releasing the lock.
    private void FaultRetirement()
    {
        _needsFault = true;
        _epochs.Lifecycle.FaultStorage(maintenance: false);
        _publisher.OfferFaultSwitch();
    }

    // Under the lock of the writes: gives back what the changes prepared since the last Publish took, none of
    // which is reserved, in the reverse of their order: the new root of an insert or a replace and the root
    // entry of an insert, which no index maps, so that no read has reached any of it.
    private void GiveBack()
    {
        _publisher.GiveBack(CollectionsMarshal.AsSpan(_prepared));
        EndAttempt();
    }

    // Under the lock of the writes, before an attempt takes ownership of any change.
    // If an allocation fails, the receiver still has no scratch for that attempt.
    private void PrepareScratch()
    {
        if (_prepared is not null)
        {
            return;
        }

        _beforeScratchAllocation?.Invoke();
        _import ??= new BlockImport(_arena);
        var prepared = new List<PreparedChange>();
        var keys = new TransactionKeys(0, _arena.Budget);
        _prepared = prepared;
        _keys = keys;
    }

    // At the end of the connection to the master: the scratch and the import are let go of, with their
    // charge. The first attempt on the next connection makes both anew (PrepareScratch).
    public void ReleaseTransferBacking()
    {
        lock (_writes)
        {
            ReleaseScratch();
            _import?.Dispose();
            _import = null;
        }
    }

    private void ReleaseScratch()
    {
        if (_prepared is { Capacity: > 0 } prepared)
        {
            _arena.Budget.Release(MemoryBudget.ArrayBytes<PreparedChange>(prepared.Capacity));
        }

        _keys?.Release();
        _prepared = null;
        _keys = null;
    }

    // Under the lock of the writes, after publication or rollback. Drop oversized scratch
    // without allocating, with its charge. A later attempt obtains its own scratch before it
    // prepares anything. The named keys count the room of both containers because every prepared
    // change names its key. At the limit (ChangePublisher.KeptRoom), 1,024 changes and the set of
    // their keys stay between attempts.
    private void EndAttempt()
    {
        var keys = _keys!;
        if (keys.Count > ChangePublisher.KeptRoom)
        {
            ReleaseScratch();
        }
        else
        {
            _prepared!.Clear();
            keys.Clear();
        }

        _skipped = 0;
        _missingUpdates?.EndAttempt();
    }

    // The key of a checked root, read where the root holds it and hashed under the seed of this instance.
    private EntityKey KeyOf(EntityTable table, in ReceivedRoot received) => ReceivedKey.Of(table, _import!, received);

    // The effect names its key (docs/design/milestone-1-engine-contract.md, "Applying what a child receives",
    // "Each key once"), whether the rule then prepares or skips its state, so a key named again after a skipped
    // state is refused too. ValidationFailed for a key an earlier effect of the transaction named.
    private void NameOnce(EntityTable table, in EntityKey key)
    {
        if (!_keys!.TryAdd(table, key))
        {
            throw NamedTwice(table, key);
        }
    }

    // A change received that would give a value of the unique index at the place given a second owner: the
    // master checks every write, so the stream contradicts what this child holds
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Unique indexes").
    private static LatticeException Taken(EntityTable table, in EntityKey key, int index) =>
        Protocol.Invalid($"A transaction received from the master gives {table.EntityType.Name} '{key}' a value of the unique index {table.Indexes[index].Definition.Name} that another entity of this child holds.");

    private static LatticeException NamedTwice(EntityTable table, in EntityKey key) =>
        new(LatticeErrorEnum.ValidationFailed, $"A transaction received from the master changes the key '{key}' of {table.EntityType.Name} twice.");

    // Gives back the root entry of an insert that was not prepared, which no index maps.
    private void ReleaseHandle(bool inserted, RootHandle handle)
    {
        if (inserted)
        {
            _roots.Release(handle);
        }
    }
}
