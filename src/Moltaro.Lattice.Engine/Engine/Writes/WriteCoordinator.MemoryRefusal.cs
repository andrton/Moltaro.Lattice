using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // For a batch builder whose addition the budget refused: frees what is retired and no read can reach, as a write
    // refused for memory does first (docs/design/write-path.md, "The refusal"). Nothing once the master closes or
    // faults.
    public void FreeRetired() => FreeRetiredNow(readsToWaitFor: false);

    // For a forwarded request whose charge the budget refused once what is retired was freed: whether memory will be
    // released without it, held by reads of retired memory or by writes admitted and not completed, so that it waits
    // for that memory rather than being refused (docs/design/write-path.md, "The refusal").
    public bool ReleasesMemory()
    {
        if (FreeRetiredNow(readsToWaitFor: true) != 0)
        {
            return true;
        }

        lock (_writes)
        {
            return HoldsPreparedMemory() || _oldestWaiter is not null;
        }
    }

    // For a connection whose piece the budget refused, while it waits in the line of memory: frees what is retired now
    // and, by the one wait of the pieces (WaitForReadsOfPieces), what reads hold once they have left; the token ends
    // the wait of this piece. That free wakes the line; a read that leaves frees nothing itself.
    public void FreeRetired(CancellationToken cancellationToken)
    {
        var epoch = FreeRetiredNow(readsToWaitFor: true);

        if (epoch == 0)
        {
            return;
        }

        bool start;
        lock (_writes)
        {
            _readsEpochs.Add(epoch);
            _piecesWaiting++;
            start = _readsWait is null;
            if (start)
            {
                _readsWait = new CancellationTokenSource();
            }
        }

        cancellationToken.UnsafeRegister(static coordinator => ((WriteCoordinator)coordinator!).StopWaitingForReads(), this);
        if (start)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static coordinator => coordinator.WaitForReadsOfPieces(), this, preferLocal: false);
        }
    }

    // On the thread pool: for the oldest epoch asked for first, waits until the reads before it have left, frees what
    // they held and goes on to the next. It ends once none is left, or once no piece waits, which cancels it.
    private void WaitForReadsOfPieces()
    {
        while (true)
        {
            long epoch;
            CancellationToken stop;
            lock (_writes)
            {
                epoch = _readsEpochs.Min;
                stop = _readsWait!.Token;
            }

            try
            {
                _epochs.WaitForReadsBefore(epoch, _isFaulted, stop);
            }
            catch (OperationCanceledException)
            {
                // No piece waits.
            }

            FreeRetiredNow(readsToWaitFor: false);

            lock (_writes)
            {
                if (!stop.IsCancellationRequested)
                {
                    _readsEpochs.Remove(epoch);
                }

                if (_piecesWaiting == 0 || _readsEpochs.Count == 0)
                {
                    _readsEpochs.Clear();
                    _readsWait!.Dispose();
                    _readsWait = null;
                    return;
                }

                // A piece came after the last one had cancelled the wait.
                if (stop.IsCancellationRequested)
                {
                    _readsWait!.Dispose();
                    _readsWait = new CancellationTokenSource();
                }
            }
        }
    }

    // Under no lock, from the token of a piece that no longer waits: the last such piece cancels the wait for reads.
    // Nothing is registered on the token of that wait, so its cancel runs nothing under the lock.
    private void StopWaitingForReads()
    {
        lock (_writes)
        {
            _piecesWaiting--;
            if (_piecesWaiting == 0)
            {
                _readsWait?.Cancel();
            }
        }
    }

    // Inside the barrier of the close and under the lock: frees what is retired and no read can reach, and returns
    // the epoch before which reads still hold retired memory when asked for it, 0 otherwise, when none does or once
    // the master closes or faults.
    private long FreeRetiredNow(bool readsToWaitFor)
    {
        if (!_barrier.TryEnter(out var scope))
        {
            return 0;
        }

        using (scope)
        {
            lock (_writes)
            {
                if (_lifecycle.Read().IsFaulted)
                {
                    return 0;
                }

                _retired.Drain();

                return readsToWaitFor ? _retired.ReadsToWaitFor() : 0;
            }
        }
    }

    // One resolution at a time per coordinator (docs/design/write-path.md, "The refusal").
    // Only the oldest waiter may stop later preparations. It waits for prepared writes to
    // release their memory, then for readers to release retired memory, and tries alone.
    // Admission order, preparation, publication and completion stay with the coordinator.
    //
    // The coordinator's write lock protects _active, the deferred FIFO and every transition.
    // Once WaitingForReads is set, only Resolve may clear _active, even on cancellation or
    // fault. That makes this one reusable work item sufficient for all reader waits.
    private sealed class MemoryRefusal(WriteCoordinator coordinator, RetiredMemory retired, ReadEpochs epochs) : IThreadPoolWorkItem
    {
        private PendingWrite? _active;
        private WriteQueue _deferred;

        // What refuses the write that waits for reads, set when the store does not confirm (RefuseWaitingForReads); its
        // wait looks at it outside the lock.
        private Exception? _refusal;
        private Func<bool>? _givesUp;

        // Under the lock: first free what is already safe. An exhausted root table with
        // no slot that can be returned cannot benefit from a drain or a wait.
        public PreparationEnum Retry(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, ref LatticeException? refusal)
        {
            write.Token.ThrowIfCancellationRequested();
            if (!CanRetry(refusal!))
            {
                prepared = null;
                return PreparationEnum.RefusedForMemory;
            }

            retired.Drain();
            var preparation = coordinator.TryPrepare(write, ref hold, out prepared, out refusal);
            if (preparation == PreparationEnum.RefusedForMemory)
            {
                write.Token.ThrowIfCancellationRequested();
            }

            return preparation;
        }

        private bool CanRetry(LatticeException refusal)
        {
            if (refusal.Limit != LatticeLimitEnum.RootSlots || retired.HasReusableRootSlot())
            {
                return true;
            }

            foreach (var prepared in coordinator.PreparedNow)
            {
                foreach (ref readonly var change in prepared.Changes)
                {
                    if (change.Handle.Generation < uint.MaxValue && change.Kind is ChangeKindEnum.Insert or ChangeKindEnum.Delete)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Under the lock: enter admission order now, even for the write still in its first hold.
        public void Begin(PendingWrite write, LatticeException refusal, ref Hold hold)
        {
            if (!CanRetry(refusal))
            {
                coordinator.DecideFailure(write, refusal, ref hold);
                return;
            }

            coordinator.AddWaiter(write);
            write.ArmDeadline(coordinator._operationTime);
            if (write.Older is not null)
            {
                write.State = PendingWriteStateEnum.WaitingForEarlier;
                OfferWaitSwitch(write, ref hold);
                return;
            }

            StartOldest(write, ref hold);
        }

        // Under the lock: another write may have prepared while this one waited for its turn.
        public void StartOldest(PendingWrite write, ref Hold hold)
        {
            _active = write;
            if (coordinator.HoldsPreparedMemory())
            {
                write.State = PendingWriteStateEnum.WaitingForPreparedWrites;
                OfferWaitSwitch(write, ref hold);
                return;
            }

            BeginWaitForReads(write, ref hold);
        }

        // Under the lock: entity order takes precedence. Defer only a write otherwise ready.
        public bool DeferIfLater(PendingWrite write)
        {
            if (_active is null || write.Admission <= _active.Admission)
            {
                return false;
            }

            write.State = PendingWriteStateEnum.Deferred;
            _deferred.Append(write);
            write.ArmDeadline(coordinator._operationTime);
            return true;
        }

        // Under the lock: completing the active write can promote another one immediately.
        // Clear it first, then release the deferred queue after completion has advanced its chain.
        public void Withdraw(PendingWrite write, OperationCanceledException cancelled, ref Hold hold)
        {
            if (write.State == PendingWriteStateEnum.Deferred)
            {
                _deferred.Remove(write);
            }

            var active = write.State == PendingWriteStateEnum.WaitingForPreparedWrites;
            if (active)
            {
                _active = null;
            }

            coordinator.DecideFailure(write, cancelled, ref hold);
            if (active)
            {
                ReleaseDeferred(ref hold);
            }
        }

        // Under the lock: the coordinator releases deferred writes after rejecting the other
        // waiters. A reader wait already handed off will observe the fault in Resolve.
        public void RejectWaitingForPreparedWrites(Func<Exception> refusal, ref Hold hold)
        {
            if (_active is { State: PendingWriteStateEnum.WaitingForPreparedWrites } write)
            {
                _active = null;
                coordinator.DecideFailure(write, refusal(), ref hold);
            }
        }

        // Under the lock: Resolve, which alone may end a write that waits for reads, ends it with this refusal.
        public void RefuseWaitingForReads(Exception refusal)
        {
            if (_active is { State: PendingWriteStateEnum.WaitingForReads })
            {
                Volatile.Write(ref _refusal, refusal);
            }
        }

        private bool GivesUp() => coordinator._lifecycle.Read().IsFaulted || Volatile.Read(ref _refusal) is not null;

        // Under the lock: check after starting ready writes and dispatching any group.
        public void CheckPreparedWrites(ref Hold hold)
        {
            if (_active is { State: PendingWriteStateEnum.WaitingForPreparedWrites } write && !coordinator.HoldsPreparedMemory())
            {
                BeginWaitForReads(write, ref hold);
            }
        }

        // A forwarded write is never resolved on the thread that submitted it, the receiver of its connection.
        private void BeginWaitForReads(PendingWrite write, ref Hold hold)
        {
            write.State = PendingWriteStateEnum.WaitingForReads;
            if (ReferenceEquals(write, hold.Own) && write.Forwarded is null && retired.ReadsToWaitFor() == 0)
            {
                hold.ResolveHere = true;
            }
            else
            {
                hold.ScheduleResolution = true;
            }
        }

        public void Execute() => Resolve(own: false);

        // Outside the lock: the submitting thread can still return its own outcome directly.
        public bool Resolve(bool own)
        {
            PendingWrite write;
            long epoch;
            lock (coordinator._writes)
            {
                write = _active!;
                epoch = coordinator._lifecycle.Read().IsFaulted ? 0 : retired.ReadsToWaitFor();
            }

            OperationCanceledException? cancelled = null;
            if (epoch != 0)
            {
                RunWaitSwitch(write);
                try
                {
                    // A protected view holds its slot until the application callback returns.
                    // This wait has no timeout (exception X6) but honors cancellation.
                    epochs.WaitForReadsBefore(epoch, _givesUp ??= GivesUp, write.Token);
                }
                catch (OperationCanceledException exception)
                {
                    cancelled = exception;
                }
            }

            var hold = new Hold { Own = own ? write : null };
            lock (coordinator._writes)
            {
                _active = null;
                var refusal = _refusal;
                _refusal = null;
                if (coordinator._lifecycle.Read().IsFaulted)
                {
                    coordinator.DecideFailure(write, InstanceLifecycle.FaultedRefusal(), ref hold);
                }
                else if (cancelled is not null)
                {
                    coordinator.DecideFailure(write, cancelled, ref hold);
                }
                else if (refusal is not null)
                {
                    coordinator.DecideFailure(write, refusal, ref hold);
                }
                else
                {
                    TryPrepareResolved(write, ref hold);
                }

                ReleaseDeferred(ref hold);
                coordinator.StartReadyAndCommit(ref hold);
            }

            // This record escaped its first hold. Even when its call gives the outcome
            // itself the last group can retain it, so drop the inputs before delivery.
            if (hold.OwnEnded)
            {
                write.LetGoOfInputs();
            }

            coordinator.CarryOutDecisions(ref hold);
            return hold.OwnEnded;
        }

        // Under the lock: the last try of a resolved write, with no other write holding prepared memory:
        // into the queue of the prepared writes, or refused for memory. A single delete that it refuses for
        // memory has one try more, with the reserve for one delete (TryPrepareReserved).
        private void TryPrepareResolved(PendingWrite write, ref Hold hold)
        {
            try
            {
                // The standing reserves of the indexes are never the reason of a refusal: every index gives
                // back what its pool holds above the lesser bound of the writes prepared, none now, and the write
                // takes its own with no top-up (docs/design/write-path.md, "The refusal").
                retired.Drain();
                coordinator._changes.GiveBackReserves();
                coordinator._waitingEntities.Release(coordinator._newestWaiter!);

                ThrowIfWithdrawn(write);
                var preparation = coordinator.TryPrepare(write, ref hold, out var prepared, out var refusal);

                if (preparation == PreparationEnum.RefusedForMemory && write.IsDelete)
                {
                    ThrowIfWithdrawn(write);
                    preparation = TryPrepareReserved(write, ref hold, out prepared, out refusal);
                }

                if (preparation == PreparationEnum.Prepared)
                {
                    _ = coordinator.TryQueue(write, prepared!, ref hold);

                    return;
                }

                if (preparation == PreparationEnum.DecidedByValue)
                {
                    return;
                }

                // A token cancelled while it was tried ends it as cancelled, not refused. A single delete refused
                // with the reserve open is refused as any write is: the bytes of the reserve bound what a single
                // delete of the schema can charge, and the blocks the arena holds the nodes it can take
                // (Headroom.DeleteReserveBytes, Storage.Arena.HoldNodeBlocks), so that only what they do not
                // count can bring it here.
                write.Token.ThrowIfCancellationRequested();
                coordinator.DecideFailure(write, refusal!, ref hold);
            }
            catch (RetirementInvariantException exception)
            {
                coordinator.FaultPreparation(write, exception, ref hold);
            }
            catch (Exception exception)
            {
                coordinator.DecideFailure(write, exception, ref hold);
            }
        }

        // Under the lock, before a try of the write: it ends as withdrawn (PendingWrite.IsWithdrawn).
        private void ThrowIfWithdrawn(PendingWrite write)
        {
            if (write.IsWithdrawn(coordinator._operationTime))
            {
                throw new OperationCanceledException(write.Token);
            }
        }

        // Under the lock, on the publishing thread: the one try of a single delete that the last ordinary try of
        // its resolution refused for memory, with the reserve for one delete open (docs/design/write-path.md, "The
        // refusal"): the budget lends this thread up to the bytes of the reserve beyond its limit
        // (Storage.Budgeting.MemoryBudget.OpenReserve), and the arena gives its held blocks to the nodes of the
        // indexes (Storage.Arena.HoldNodeBlocks). The reserve is closed in a finally, before anything else of
        // the hold runs, so that no other write, and nothing of this one after its preparation, takes from it.
        // It is whole again once the delete has ended and what it retired is freed, which a later delete that
        // needs it waits for in its own resolution.
        private PreparationEnum TryPrepareReserved(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
        {
            coordinator._budget.OpenReserve();

            try
            {
                return coordinator.TryPrepare(write, ref hold, out prepared, out refusal);
            }
            finally
            {
                coordinator._budget.CloseReserve();
            }
        }

        // Under the lock: the deferred writes start, in their order, as the end of a resolution lets them.
        public void ReleaseDeferred(ref Hold hold)
        {
            while (_deferred.TakeFirst() is { } deferred)
            {
                hold.AddReady(deferred);
            }
        }

        private static void OfferWaitSwitch(PendingWrite write, ref Hold hold)
        {
            if (!write.Waited)
            {
                hold.WaitSwitch = write;
            }
        }

        // After the lock: offer the test switch only at the first wait of a resolution.
        public void RunWaitSwitch(PendingWrite write)
        {
            if (!write.Waited)
            {
                write.Waited = true;
                retired.RunWaitSwitch();
            }
        }
    }
}
