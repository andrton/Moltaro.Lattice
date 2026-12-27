using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Children;

// The master's load of one child (docs/design/milestone-1-engine-contract.md,
// "Replication transport and initial loading"). Register takes the published sequence
// S, the slot fence, root counts and a delivery cursor under the writes lock. Every
// root live at S is below the fence. The tail delivers every change after S,
// including inserts beyond the fence. A copy can see deletion, reuse or a newer
// root. The child reconciles copies and changes by key and last mutation sequence.
//
// Each copy protects one immutable root and its owned blocks under a read epoch.
// Protection ends before sending. The scan remembers no keys and retains no slot,
// retired root or deletion mark. Application read limits do not govern this scan.
// End reads R under the writes lock because a copy can already contain a stamp
// ahead of the published position. Every copy is covered by R, where the child
// becomes Ready once it has applied the stream through that position.
//
// Acknowledgement can release blocks or revoke a claim. It takes the writes lock
// first, then the affected cursor's gate. Reset runs after both locks.
internal sealed class Capture
{
    private readonly Arena _arena;

    private readonly RootTable _roots;

    private readonly ReadEpochs _epochs;

    private readonly PositionClock _clock;

    private readonly Lock _writes;

    private readonly EntityTables _tables;

    public Capture(
        Arena arena,
        RootTable roots,
        ReadEpochs epochs,
        PositionClock clock,
        Lock writes,
        DeliveryTail tail,
        EntityTables tables,
        HelloBody hello,
        byte[] savedSchema)
    {
        _arena = arena;
        _roots = roots;
        _epochs = epochs;
        _clock = clock;
        _writes = writes;
        Tail = tail;
        _tables = tables;
        Hello = hello;
        SavedSchema = savedSchema;
    }

    // The Hello of the master, which a child it accepts receives as its HelloReply.
    public HelloBody Hello { get; }

    // The schema in its compiled form (Replication.Load.SchemaTransfer).
    public byte[] SavedSchema { get; }

    // Senders copy under each cursor's own lock and wait for more outside it.
    public DeliveryTail Tail { get; }

    // Under the lock of the writes, registers the capture of a child and returns what it starts
    // from (see the class). Unavailable once the database faulted.
    public CaptureStart Register(Action reset)
    {
        if (_epochs.Lifecycle.Read().IsFaulted)
        {
            throw InstanceLifecycle.FaultedRefusal();
        }

        var captureStart = _clock.Sequence;
        var cursor = Tail.Subscribe(captureStart, reset);
        cursor.Loading = true;

        return new CaptureStart(captureStart, _roots.SlotExtent, [.. _tables.InSchemaOrder.Select(table => (long)table.Count)], cursor);
    }

    // Under the lock of the writes, registers a child that comes back with what it has applied, and returns its cursor and
    // the published sequence, at which it has caught up. Null when it needs a load: its leadership is unknown here or ended
    // before its sequence, so it holds a state this master never had; or the tail no longer holds the change after it.
    public (DeliveryCursor Cursor, ulong Readiness)? Resume(in HelloBody child, Action reset)
    {
        if (_epochs.Lifecycle.Read().IsFaulted)
        {
            throw InstanceLifecycle.FaultedRefusal();
        }

        var published = _clock.Sequence;
        if (_clock.Leaderships.EndOf(child.Leadership) is not { } end || child.Sequence > Math.Min(end, published))
        {
            return null;
        }

        return Tail.Resume(child.Instance, child.Sequence, published, reset) is { } cursor ? (cursor, published) : null;
    }

    // Copies the root of the slot into the buffer when the slot holds a live root (see the class): its
    // type id and the sequence of its last mutation, little-endian, then what BlockExport writes. False,
    // with the buffer as it was, when the slot holds none. ObjectDisposedException once the database is
    // closed, and Unavailable once it is faulted: the protection of reads refuses to be entered. The token,
    // the close of the master, ends a wait for a slot of the protection, as it does for a read with a
    // token (ReadEpochs.Enter), with OperationCanceledException.
    public bool TryCopy(uint slot, TransferBuffer buffer, CancellationToken cancellationToken)
    {
        var protection = _epochs.Enter(cancellationToken);

        try
        {
            ref var entry = ref _roots.EntryOfSlot(slot);

            if (!EntityTable.TryTakeLive(ref entry, _epochs, _clock, cancellationToken, out var root, out var lastMutation, out var memberMark))
            {
                return false;
            }

            // The type id of a lifetime found live, which stays that lifetime while the protection is held.
            var typeId = entry.TypeId;

            RootEnvelope.Write(buffer, typeId, lastMutation, memberMark);
            BlockExport.Write(buffer, _arena, _tables.Stored(typeId).Layout, root);

            return true;
        }
        finally
        {
            _epochs.Exit(protection);
        }
    }

    // Ends the copy of the capture of the cursor, in one hold of the lock of the writes, and returns R, the
    // published sequence read in it (see the class). The tail stays held for the child from S.
    public ulong End(DeliveryCursor cursor)
    {
        lock (_writes)
        {
            if (cursor.Block is null)
            {
                throw new IOException("The capture lost its claim on delivery.");
            }

            Tail.EndCapture(cursor);

            return _clock.Sequence;
        }
    }

    // The child of the cursor has applied everything it received up to the sequence (DeliveryTail
    // .Acknowledge): false for a sequence no child can have applied.
    public bool Acknowledge(DeliveryCursor cursor, ulong applied)
    {
        bool accepted;
        lock (_writes)
        {
            accepted = Tail.Acknowledge(cursor, applied);
        }

        Tail.ResetRevoked();
        return accepted;
    }
}
