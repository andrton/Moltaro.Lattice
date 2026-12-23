using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    // Startup owns the session inside the close barrier until it publishes Ready under
    // the state lock. Only then does the shared close take responsibility for release.
    private ILatticePersistenceSession? _persistenceSession;

    // On a Durable master that is Ready: its store, and its checkpoint and the worker that starts it, which the close
    // waits for before it frees the arena and closes the session. Set under the state lock with the session.
    private DurableStore? _store;

    private Checkpoint? _checkpoint;

    private Task? _checkpointing;

    // On a Durable master that is Ready: its own work on the store (WriteCoordinator.WatchStoreAsync), which the
    // close waits for before it closes the session. Set under the state lock with the session.
    private Task? _watching;

    // After a fault of a Durable master that was Ready: the release of its store (ReleaseAfterFault), which owns the
    // session from then on; the close waits for it in place of closing the session. Set under the state lock.
    private Task? _releasing;

    private async ValueTask OpenDurableAsync(ILatticePersistenceProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            if (!_barrier.TryEnter(out var scope))
            {
                throw new OperationCanceledException(_closing.Token);
            }

            using (scope)
            {
                await AcquireMasterAsync(provider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            try
            {
                await CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // Shared close reports its own failure to close waiters. The open must
                // preserve the earlier failure that prevented startup.
            }

            throw;
        }
    }

    private async ValueTask AcquireMasterAsync(ILatticePersistenceProvider provider, CancellationToken cancellationToken)
    {
        var time = _testInputs?.DeliveryTime ?? TimeProvider.System;
        var started = time.GetTimestamp();

        // Armed once, the deadline reads no clock when it ends, so on the system clock it may end up to a millisecond early.
        using var deadline = new CancellationTokenSource(_options.OpenTimeout, time);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token, deadline.Token);
        var token = opening.Token;

        // The calls to the session take a token that the application and the close never cancel on their own thread
        // (SessionCancellation); the deadline's timer cancels it at once.
        using var call = new SessionCancellation(token, deadline.Token);
        ILatticePersistenceSession? session = null;

        try
        {
            CheckDeadline();
            var name = _options.DatabaseName!;
            var candidate = _options.Schema is { } schema ? new DurableCatalog(schema, name) : null;
            CheckDeadline();

            // The provider has the stored catalog read inside its open, before it advances the leadership number, so
            // that a refused open leaves the store as it was (ILatticePersistenceProvider.OpenAsync). A new store is not
            // checked: its catalog is the candidate this open installed.
            (Guid Id, ulong History, DatabaseLayout Layout)? stored = null;
            session = await provider.OpenAsync(candidate?.Bytes, bytes => stored = DurableCatalog.Read(bytes.Span, candidate, name), call.Token)
                .ConfigureAwait(false);
            CheckDeadline();
            var catalog = stored ?? DurableCatalog.Read(session.Catalog.Span, candidate, name);
            CheckDeadline();
            var parts = Build(catalog.Layout.Schema, catalog.History, child: false, catalog.Layout);
            CheckDeadline();
            var unsaved = new UnsavedChanges(_budget, _testInputs?.CheckpointTime ?? TimeProvider.System, _options.CheckpointJournalBytes);
            Recovery = await DurableRecovery.RecoverAsync(session, parts, unsaved, call.Token).ConfigureAwait(false);
            CheckDeadline();

            // The journal numbers on from the last ID of the store, the highest a recovered root holds, set before
            // Ready, so that no pass takes a lower mark.
            parts.Roots.LastNumber = _testInputs?.InitialStoredRootId ?? session.HeadAtOpen.LastRootId;
            var store = new DurableStore(session, parts, _testInputs?.OperationTime ?? TimeProvider.System,
                _options.PersistenceAttemptTimeout, _options.PersistenceRecoveryTimeout, _options.LeadershipCheckInterval,
                _testInputs?.LeadershipTime ?? TimeProvider.System, _closing.Token, unsaved,
                _testInputs?.WaitingForTurn);
            await store.InitializeAsync(_options.OperationRetention, call.Token).ConfigureAwait(false);
            parts.Coordinator.Attach(store);
            var checkpoint = new Checkpoint(session, parts, _epochs, store, _options.CheckpointAge,
                _options.PersistenceAttemptTimeout, _testInputs?.CheckpointBatchRoots, _testInputs?.BeforeCheckpointCopy,
                _testInputs?.BeforeCheckpointRemovals);
            CheckDeadline();
            var resolved = await ResolveListenerAsync(token).ConfigureAwait(false);
            CheckDeadline();
            StartListener(parts, catalog.Id, resolved);
            lock (_stateLock)
            {
                CheckDeadline();
                BecomeReady();
                _persistenceSession = session;
                _store = store;
                _checkpoint = checkpoint;
                if (_testInputs?.DisableBackgroundMaintenance != true)
                {
                    _checkpointing = InstanceWorker.Start(() => checkpoint.RunWorkerAsync(_closing.Token));
                }

                // The check of the leadership and the rotation and retirement of the generations are no maintenance: the
                // first keeps a master from serving after it lost its store, the others keep the generations a child
                // stamps admitted and the receipts bounded.
                _watching = InstanceWorker.Start(parts.Coordinator.WatchStoreAsync);

                session = null;
            }
        }
        catch (BudgetRefusedException exception)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable,
                "This master cannot open the persistent catalog within its available memory.", exception);
        }
        catch (ObjectDisposedException) when (IsClosed)
        {
            throw new OperationCanceledException(_closing.Token);
        }
        catch (OperationCanceledException exception)
        {
            // Decide before release. A caller cancelling during cleanup cannot replace
            // an open timeout that has already occurred.
            cancellationToken.ThrowIfCancellationRequested();
            if (IsClosed)
            {
                throw new OperationCanceledException(_closing.Token);
            }

            throw new LatticeException(LatticeErrorEnum.Unavailable,
                $"The durable store could not be opened within {_options.OpenTimeout}.", exception);
        }
        finally
        {
            if (session is not null)
            {
                if (_listener is not null)
                {
                    _aborting = _listener.StopAsync(abort: true);
                }

                // Even if timer delivery or close notification is delayed, discard
                // immediately once the deadline or close has been observed.
                var release = cancellationToken.IsCancellationRequested || IsClosed || time.GetElapsedTime(started) >= _options.OpenTimeout
                    ? new CancellationToken(canceled: true)
                    : call.Token;
                try
                {
                    await session.CloseAsync(release).ConfigureAwait(false);
                }
                catch
                {
                    // The provider must discard the connection even on failure. Preserve
                    // the earlier error or cancellation.
                }
            }
        }

        // The linked token wakes I/O. Its notification can trail a cancellation,
        // close or timer, so check the sources themselves at each handoff.
        void CheckDeadline()
        {
            if (IsClosed || time.GetElapsedTime(started) >= _options.OpenTimeout)
            {
                throw new OperationCanceledException(token);
            }

            token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // Under the state lock, after a fault: a Durable master that is Ready lets its store go as soon as the turn in
    // progress and the checkpoint in progress end, without waiting for the close, so that another master can open the
    // store at once.
    private void ReleaseAfterFault()
    {
        if (_persistenceSession is not { } session)
        {
            return;
        }

        _persistenceSession = null;
        var store = _store!;
        var checkpoint = _checkpoint!;
        _releasing = InstanceWorker.Start(async () =>
        {
            await store.EndAsync().ConfigureAwait(false);
            await checkpoint.StopAsync().ConfigureAwait(false);
            await CloseSessionAsync(session).ConfigureAwait(false);
        });
    }

    // Releases the leadership within OpenTimeout, and discards the connection that held it after that; on the system clock
    // the deadline, armed once, may end up to a millisecond early.
    private async Task CloseSessionAsync(ILatticePersistenceSession session)
    {
        using var deadline = new CancellationTokenSource(_options.OpenTimeout, _testInputs?.DeliveryTime ?? TimeProvider.System);
        await session.CloseAsync(deadline.Token).ConfigureAwait(false);
    }

    // Only the Durable path has a deadline for the whole open. Resolve a host name
    // before binding so the provider's leadership is never held across an unbounded lookup.
    private async ValueTask<IPAddress[]?> ResolveListenerAsync(CancellationToken cancellationToken)
    {
        if (_options.ListenUri is not { } address || IPAddress.TryParse(address.DnsSafeHost, out _))
        {
            return null;
        }

        try
        {
            var resolve = _testInputs?.ResolveListenHostAsync ?? Dns.GetHostAddressesAsync;
            return await resolve(address.DnsSafeHost, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            throw ListenFailure(address, exception);
        }
    }
}
