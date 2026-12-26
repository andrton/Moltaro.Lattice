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
// - A read that enters after the close, a fault or the end of its load finds the mark in the lifecycle of the
//   instance (Lifecycle.InstanceLifecycle) and leaves at once; the close takes its read mark after Closed is
//   visible and waits for the reads that entered before it (Close, WaitForReadsBefore). LightEpoch's
//   Dispose does not wait for protected threads.
// - The end of a load of a child takes every slot for good (EndAsync), since its mark goes with the next load and
//   a read can come late, with a reference to this one (docs/design/arena-protocol.md, "The end of a load").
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
    // No slot: the read was refused (TryEnter).
    public const int Refused = -1;

    // A slot that no read holds.
    private const long Free = 0;

    // Beside the epoch in the slot of a view, which holds it while the callback of the application runs: what makes a
    // reload that waits for the callback say so (HoldsView). An epoch never reaches it.
    private const long OfView = 1L << 62;

    // A slot that no read takes any more: later than every epoch, so that it holds nothing back.
    private const long Ended = long.MaxValue;

    // Between two looks at the slots that are still held at the end of a load. A read holds its slot for microseconds; only
    // a callback of the application holds one for longer.
    private static readonly TimeSpan LookPause = TimeSpan.FromMilliseconds(1);

    private readonly EpochSlot[] _slots;

    // The slots less one: a number masked with it is a slot of the table.
    private readonly int _mask;

    // The current epoch, from 1. Only the publishing thread and the close move it on.
    private long _current = 1;

    // Every slot has been taken for good.
    private bool _hasEnded;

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

    // The lifecycle of the instance, whose marks Closed, Faulted and Reloading refuse a read (TryEnter). A read
    // loads its word, and only that, on its ordinary path; what reads the protection of reads reads the
    // state of the instance there as well.
    public InstanceLifecycle Lifecycle { get; }

    // Whether the load has ended (EndAsync). Read after the word of the lifecycle: a word that does not refuse a read of an
    // ended load shows the next one, and this was set before it.
    public bool HasEnded => Volatile.Read(ref _hasEnded);

    // The number of slots: how many reads can be inside at once without waiting.
    public int SlotCount => _slots.Length;

    // The number of slots a table has on this host: two for each processor, at least 128, rounded up to a
    // power of two. The headroom holds what the slots take and what a read on each can hold (Headroom).
    public static int HostSlotCount() => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(128, 2 * Environment.ProcessorCount));

    // The current epoch: the tag of what the publishing thread retires now. Read by the publishing thread,
    // which is the only one that moves it on besides the close.
    public long Current => Volatile.Read(ref _current);

    // Enters a read and returns the slot it holds, which the read gives to Exit; or Refused, holding none, once
    // the instance is closed or faulted or the load has ended, so that the caller can wait for the next load, or let go
    // of what it holds, before it reports the refusal (LifecycleState.ReadRefusal). A read takes no lock and writes only
    // its slot.
    //
    // When every slot is held it waits for one to be left, spinning and then yielding its processor.
    // An owned read holds its slot for one engine step. A protected view holds its slot while the
    // application callback runs. The caller keeps that callback short because all slots can be held
    // by viewers (exception X6 and docs/design/arena-protocol.md, "Protected views").
    // The token of an asynchronous read ends the wait with OperationCanceledException. It is
    // checked only after every slot was found held.
    //
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TryEnter(CancellationToken cancellationToken = default) => Claim(closeRefuses: true, mark: 0, cancellationToken);

    // Enters a view as TryEnter does. A call of its own: inlined into a view, it leaves the compiler no room to inline the
    // lookup by the key.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int TryEnterView() => Claim(closeRefuses: true, OfView, CancellationToken.None);

    // Enters a read as TryEnter does, and throws the refusal.
    public int Enter(CancellationToken cancellationToken = default)
    {
        var slot = Claim(closeRefuses: true, mark: 0, cancellationToken);

        return slot != Refused ? slot : throw Lifecycle.Read().ReadRefusal();
    }

    // Enters for the checkpoint as Enter does, but only a fault refuses it: the close waits for the
    // checkpoint before it frees the arena, and its last checkpoint reads the arena after the close began.
    public int EnterForCheckpoint(CancellationToken cancellationToken)
    {
        var slot = Claim(closeRefuses: false, mark: 0, cancellationToken);

        return slot != Refused ? slot : throw InstanceLifecycle.FaultedRefusal();
    }

    // Nearly every read finds the slot of its processor free, so the search for another one is kept out of its path.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Claim(bool closeRefuses, long mark, CancellationToken cancellationToken)
    {
        var slot = Thread.GetCurrentProcessorId() & _mask;

        return TryClaim(slot, mark) ? Admit(slot, closeRefuses) : ClaimAnother(slot, closeRefuses, mark, cancellationToken);
    }

    // The slot of a read that has claimed it, or Refused with the slot given back.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Admit(int slot, bool closeRefuses)
    {
        if (!Refuses(closeRefuses))
        {
            return slot;
        }

        Exit(slot);

        return Refused;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ClaimAnother(int first, bool closeRefuses, long mark, CancellationToken cancellationToken)
    {
        var spinner = default(SpinWait);

        while (true)
        {
            for (var probe = 0; probe < _slots.Length; probe++)
            {
                var slot = (first + probe) & _mask;

                if (TryClaim(slot, mark))
                {
                    return Admit(slot, closeRefuses);
                }
            }

            if (Volatile.Read(ref _slotSwitch) is not null)
            {
                RunSlotSwitch();
            }

            if (Refuses(closeRefuses) || HasEnded)
            {
                return Refused;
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

    // Whether a view is inside, with its callback, for the status of a child that waits for it to leave.
    public bool HoldsView
    {
        get
        {
            foreach (ref var slot in _slots.AsSpan())
            {
                var held = Volatile.Read(ref slot.Epoch);

                if ((held & OfView) != 0 && held != Ended)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // The end of the load, once Reloading is in the lifecycle: takes every slot for good, each when the read that holds it
    // has left, and completes when it has them all: no read is inside and none ever will be. The interlocked change that
    // set the mark is a full fence, as the claim of a slot is: either a read finds the mark, or its slot is found held.
    // It holds no thread while it waits, and has no limit of its own: a view callback of the application ends when it
    // ends (exception X6). The token, the close, ends it with OperationCanceledException.
    public async Task EndAsync(CancellationToken cancellationToken)
    {
        while (!TryTakeAll())
        {
            await Task.Delay(LookPause, cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _hasEnded, true);
    }

    private bool TryTakeAll()
    {
        var hasAll = true;

        foreach (ref var slot in _slots.AsSpan())
        {
            var held = Interlocked.CompareExchange(ref slot.Epoch, Ended, Free);
            hasAll &= held is Free or Ended;
        }

        return hasAll;
    }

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
    private bool TryClaim(int slot, long mark)
    {
        ref var epoch = ref _slots[slot].Epoch;

        return Volatile.Read(ref epoch) == Free && Interlocked.CompareExchange(ref epoch, Volatile.Read(ref _current) | mark, Free) == Free;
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
            var held = Volatile.Read(ref slot.Epoch) & ~OfView;

            if (held != Free && held < oldest)
            {
                oldest = held;
            }
        }

        return oldest;
    }
}
