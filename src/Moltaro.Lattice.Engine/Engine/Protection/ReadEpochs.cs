using System.Numerics;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Protection;

// Adapted from Garnet/Tsavorite (https://github.com/microsoft/garnet), the class LightEpoch of
// libs/storage/Tsavorite/cs/src/core/Epochs/LightEpoch.cs at commit
// 3d104a76ec410499545bc7fb39d0e3168f8ee709; MIT licence, Copyright (c) Microsoft Corporation (see
// THIRD-PARTY-NOTICES.md).
//
// The protection of the reads of the data of one load by epochs (docs/design/arena-protocol.md, "Deferred
// reclamation"). The load has one epoch, a number that only grows, and a table of slots. A read
// enters by writing the current epoch into a free slot and leaves by clearing it; that slot is the only
// memory it writes, and no other read writes it while it is held. The publishing thread retires what a read
// could still reach, tagged with the current epoch (RetiredMemory), and frees it once every slot is free
// or holds a later epoch. A publication does not wait for a read. Reclamation can wait for
// every older slot to be cleared, including slots held by a protected viewer.
//
// What is taken from LightEpoch: the table of padded slots of one instance, sized as LightEpoch sizes
// it and rounded up to a power of two (below); entering by a compare-and-swap of the current epoch
// into a free slot (TryClaimEntry); one epoch for the instance that only the publishing thread moves on
// (BumpCurrentEpoch); and the safe epoch, one below the oldest epoch a slot holds
// (ComputeNewSafeToReclaimEpoch). What differs, and why:
// - No static or thread-static state, and no limit on the number of instances (AGENTS.md,
//   principles 9 and 10). LightEpoch keeps the slot of a thread in thread-static memory, indexed by
//   an instance id from a static table of 1,024. Here a read starts its search at the slot of the
//   processor it runs on and keeps the slot it took in a local, which it gives to Exit: a read
//   enters and leaves within one call, so it needs no memory of its own between them. Measured: 9 ns
//   for one enter and leave on one thread, 37 to 44 ns on 20; a thread-static start measured 8 to 11
//   and 19 to 24 ns.
// - A read leaves by a store with release semantics, not an interlocked exchange: no reader waits
//   on a semaphore to be woken (LightEpoch's waiters), so nothing has to be read after the store.
// - A full table is waited out by spinning (Enter), not on a semaphore.
// - No read ever runs a deferred action. LightEpoch drains its list from every thread that
//   acquires or releases; here what is retired lives in the arena, the table of root entries and
//   the primary index, which only the thread holding the lock of the writes changes, so only that
//   thread frees (RetiredMemory).
// - A read that enters after the close or a fault finds the mark in the lifecycle of the instance
//   (Lifecycle.InstanceLifecycle) and leaves at once; the close takes its read mark after Closed is
//   visible and waits for the reads that entered before it (Close, WaitForReadsBefore). LightEpoch's
//   Dispose does not wait for protected threads.
//
// Why a read and the publishing thread never miss each other (the .NET memory model, not that of x64).
// The publishing thread first unlinks what it retires, by a store with release semantics (the index, the root
// entry: Entities.ChangePublisher), then moves the epoch on by Interlocked.Increment, a full fence, and
// only then reads the slots (Advance). A read reads the epoch, writes it into a slot by
// Interlocked.CompareExchange, a full fence, and only then reads the index and the roots. Of two
// threads that each write one place and then read the other's, behind full fences, at least one
// sees the other's write: either the publishing thread sees the slot held, with an epoch that keeps what it
// retired from being freed, or the read sees the unlinked state and cannot reach what was retired.
// A read that announced an epoch above the tag of a retired thing read the epoch after the
// increment that followed the unlink, so it sees the unlink as well. A read leaves by Volatile.Write,
// a release: everything it read is read before the publishing thread reads the slot free, by Volatile.Read,
// frees anything.
//
// The number of slots: the larger of 128 and twice the logical processors, as LightEpoch takes it,
// rounded up to a power of two, so that the number of a processor masked with the slots less one is
// a slot of the table (Enter) without a division on the path of every read.
//
// Memory: 128 bytes a slot, 16 KiB at up to 64 logical processors. Nothing per thread.
internal sealed class ReadEpochs
{
    // A slot that no read holds.
    private const long Free = 0;

    private readonly EpochSlot[] _slots;

    // The slots less one: a number masked with it is a slot of the table.
    private readonly int _mask;

    // The current epoch, from 1. Only the publishing thread and the close move it on.
    private long _current = 1;

    // An action at the next read cut under protection (EngineDatabase.ArmReadSwitch): before reading a
    // root found by key or search, in a view after its lookup missed, and where a round of an
    // enumeration found none at the end of its table.
    // A read only loads a null field when the switch is unarmed.
    private Action<RootHandle>? _readSwitch;

    // An action at the next read that finds every slot held (EngineDatabase.ArmSlotSwitch).
    private Action? _slotSwitch;

    public ReadEpochs(InstanceLifecycle lifecycle)
    {
        Lifecycle = lifecycle;
        _slots = new EpochSlot[HostSlotCount()];
        _mask = _slots.Length - 1;
    }

    // The lifecycle of the instance, whose marks Closed and Faulted refuse a read (TryEnter). A read
    // loads its word, and only that, on its ordinary path; what reads the protection of reads reads the
    // state of the instance there as well.
    public InstanceLifecycle Lifecycle { get; }

    // The number of slots: how many reads can be inside at once without waiting.
    public int SlotCount => _slots.Length;

    // The number of slots a table has on this host: two for each processor, at least 128, rounded up to a
    // power of two. The headroom holds what the slots take and what a read on each can hold (Headroom).
    public static int HostSlotCount() => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(128, 2 * Environment.ProcessorCount));

    // The current epoch: the tag of what the publishing thread retires now. Read by the publishing thread,
    // which is the only one that moves it on besides the close.
    public long Current => Volatile.Read(ref _current);

    // Enters a read and returns the slot it holds, which the read gives to Exit. A read takes no lock
    // and writes only its slot. ObjectDisposedException of the database after the close, and
    // LatticeException with Unavailable once the database is faulted (LifecycleState.ThrowForRead).
    //
    // When every slot is held it waits for one to be left, spinning and then yielding its processor.
    // An owned read holds its slot for one engine step. A protected view holds its slot while the
    // application callback runs. The caller keeps that callback short because all slots can be held
    // by viewers (exception X6 and docs/design/arena-protocol.md, "Protected views").
    // The token of an asynchronous read ends the wait with OperationCanceledException. Enter
    // checks it only after finding every slot held.
    public int Enter(CancellationToken cancellationToken = default)
    {
        if (!TryEnter(cancellationToken, out var slot))
        {
            // A mark, once set, stays: the word read again refuses the read as well.
            throw Lifecycle.Read().ReadRefusal();
        }

        return slot;
    }

    // Enters a read as Enter does, but returns false, holding no slot, where Enter refuses the read after
    // the close or once the database is faulted, so that the caller can let go of what it holds before it
    // reports the refusal (LifecycleState.ReadRefusal).
    public bool TryEnter(CancellationToken cancellationToken, out int slot) =>
        TryEnter(cancellationToken, closeRefuses: true, out slot);

    // Enters for the checkpoint as Enter does, but only a fault refuses it: the close waits for the
    // checkpoint before it frees the arena, and its last checkpoint reads the arena after the close began.
    public int EnterForCheckpoint(CancellationToken cancellationToken)
    {
        if (!TryEnter(cancellationToken, closeRefuses: false, out var slot))
        {
            throw InstanceLifecycle.FaultedRefusal();
        }

        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEnter(CancellationToken cancellationToken, bool closeRefuses, out int slot)
    {
        var start = Thread.GetCurrentProcessorId();
        var spinner = default(SpinWait);

        while (true)
        {
            for (var probe = 0; probe < _slots.Length; probe++)
            {
                slot = (start + probe) & _mask;

                if (!TryClaim(slot))
                {
                    continue;
                }

                if (Refuses(closeRefuses))
                {
                    Exit(slot);

                    return false;
                }

                return true;
            }

            if (Volatile.Read(ref _slotSwitch) is not null)
            {
                RunSlotSwitch();
            }

            if (Refuses(closeRefuses))
            {
                slot = 0;

                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            spinner.SpinOnce();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Refuses(bool closeRefuses)
    {
        var state = Lifecycle.Read();

        return closeRefuses ? state.RefusesReads : state.IsFaulted;
    }

    // Leaves the slot a read took. The release orders everything the read read before the slot is
    // seen free (see the class).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Exit(int slot) => Volatile.Write(ref _slots[slot].Epoch, Free);

    // Under the lock of the writes: moves the epoch on and returns the safe epoch, the latest epoch whose
    // retired things no read in progress can reach: one below the oldest epoch a slot holds, or the epoch
    // before the new one when no slot is held.
    public long Advance()
    {
        // The full fence of the increment: what the publishing thread unlinked before is seen by every read
        // that reads the new epoch, and the slots are read after it.
        var current = Interlocked.Increment(ref _current);

        return OldestHeld(current) - 1;
    }

    // Whether a read that entered with an epoch below this one is still inside.
    public bool HasReadsBefore(long epoch) => OldestHeld(epoch) < epoch;

    // Returns once no read that entered with an epoch below this one is inside: for the close, and
    // for a write under memory pressure, which waits for the reads that hold retired memory. The wait
    // ends for the reason Enter gives; a read that enters meanwhile announces a later epoch, because
    // the caller moved the epoch on before. It spins, then yields its processor, then sleeps. The
    // token cancels it, with OperationCanceledException.
    public void WaitForReadsBefore(long epoch, bool stopOnFault, CancellationToken cancellationToken)
    {
        var spinner = default(SpinWait);

        while (HasReadsBefore(epoch))
        {
            // A resolving write can give up its retry. Close must still wait for every view.
            if (stopOnFault && Lifecycle.Read().IsFaulted)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            spinner.SpinOnce();
        }
    }

    // The read mark of the close, taken once Closed is in the lifecycle: moves the epoch on and returns
    // the epoch the reads after the mark announce at the least. A read that entered before it goes on;
    // one that enters after it finds Closed and leaves at once, and the close waits for the others with
    // WaitForReadsBefore. The interlocked or that set Closed and this increment are full fences, as the
    // claim of a slot is: either a read finds Closed, or the close finds its slot held with an epoch
    // below the mark.
    public long Close() => Interlocked.Increment(ref _current);

    // A slot taken by a compare-and-swap of the current epoch into it, when it is free. The full fence
    // of the exchange orders the read of the lifecycle and of everything the read reads after it (see the
    // class).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryClaim(int slot)
    {
        ref var epoch = ref _slots[slot].Epoch;

        return Volatile.Read(ref epoch) == Free && Interlocked.CompareExchange(ref epoch, Volatile.Read(ref _current), Free) == Free;
    }

    // Arms a one-shot action at the next read cut under protection.
    public void ArmReadSwitch(Action<RootHandle> action) => Volatile.Write(ref _readSwitch, action);

    // Arms a one-shot action at the next read that finds every slot held, outside the protection.
    public void ArmSlotSwitch(Action action) => Volatile.Write(ref _slotSwitch, action);

    // Kept out of the reads, which spin here: an unarmed switch costs each round one field load.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RunSlotSwitch() => Interlocked.Exchange(ref _slotSwitch, null)?.Invoke();

    // Offers the read switch inside the epoch with the handle of a found root, or a default handle
    // where a read found none. An unarmed switch costs one field load.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OfferReadSwitch(RootHandle handle)
    {
        if (_readSwitch is not null)
        {
            RunReadSwitch(handle);
        }
    }

    private void RunReadSwitch(RootHandle handle) => Interlocked.Exchange(ref _readSwitch, null)?.Invoke(handle);

    // The oldest epoch a slot holds, or the given one when no slot holds an older one.
    private long OldestHeld(long epoch)
    {
        var oldest = epoch;

        foreach (ref var slot in _slots.AsSpan())
        {
            var held = Volatile.Read(ref slot.Epoch);

            if (held != Free && held < oldest)
            {
                oldest = held;
            }
        }

        return oldest;
    }
}
