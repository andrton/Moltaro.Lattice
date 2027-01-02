using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Replication;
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

    // After a fault of a Durable master: the release of its store (ReleaseAfterFault), which owns the session from then on;
    // the close waits for it in place of closing the session. Set under the state lock.
    private Task? _releasing;

    // Since when this instance ends, by the clock of the delivery: its close or its fault, whichever came first. Set once
    // under the state lock, before anything of that end is waited for.
    private long? _endsSince;

    // The clock of an open, of a close and of the delivery to children.
    private TimeProvider DeliveryTime => _testInputs?.DeliveryTime ?? TimeProvider.System;

    private async ValueTask AcquireMasterAsync(ILatticePersistenceProvider provider, CancellationToken cancellationToken)
    {
        var time = DeliveryTime;
        var started = time.GetTimestamp();

        // How long a provider that breaks its duty and does not return at its token is waited for.
        var rest = _options.PersistenceAttemptTimeout;

        // Armed once, the deadline reads no clock when it ends, so on the system clock it may end up to a millisecond early.
        using var deadline = new CancellationTokenSource(_options.OpenTimeout, time);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token, deadline.Token);
        var token = opening.Token;
        ILatticePersistenceSession? session = null;

        try
        {
            CheckDeadline();
            var name = _options.DatabaseName!;
            var candidate = _options.Schema is { } schema ? new DurableCatalog(schema, name) : null;
            CheckDeadline();

            // The random half of the number of the leadership tells it from one that a failover lost and whose place in the
            // order it takes again (docs/design/write-path.md).
            var nonce = _testInputs?.LeadershipNonce?.Invoke() ?? (uint)DrawSeed();
            (session, var stored) = await OpenSessionAsync(provider, candidate, name, nonce, token, rest, time).ConfigureAwait(false);
            CheckDeadline();
            var catalog = stored ?? DurableCatalog.Read(session.Catalog.Span, candidate, name);
            CheckDeadline();
            var leaderships = LeadershipsOf(session.HeadAtOpen, nonce);
            var parts = Build(catalog.Layout.Schema, catalog.History, leaderships, child: false, catalog.Layout).Parts!;
            CheckDeadline();
            var unsaved = new UnsavedChanges(_budget, _testInputs?.CheckpointTime ?? TimeProvider.System, _options.CheckpointJournalBytes);
            Recovery = await DurableRecovery.RecoverAsync(session, parts, unsaved, token, rest, time).ConfigureAwait(false);
            CheckDeadline();

            // The journal numbers on from the last ID of the store, the highest a recovered root holds, set before
            // Ready, so that no pass takes a lower mark.
            parts.Roots.LastNumber = _testInputs?.InitialStoredRootId ?? session.HeadAtOpen.LastRootId;
            var store = new DurableStore(session, parts, _testInputs?.OperationTime ?? TimeProvider.System,
                _options.PersistenceAttemptTimeout, _options.PersistenceRecoveryTimeout, _options.LeadershipCheckInterval,
                _testInputs?.LeadershipTime ?? TimeProvider.System, _closing.Token, unsaved,
                _testInputs?.WaitingForTurn, _testInputs?.BeforeStoreCall, _testInputs?.BeforeStoreEnds);
            await store.InitializeAsync(_options.OperationRetention, token).ConfigureAwait(false);
            parts.Coordinator.Attach(store);
            var checkpoint = new Checkpoint(session, parts, store, _options.CheckpointAge,
                _options.PersistenceAttemptTimeout, _testInputs?.CheckpointBatchRoots, _testInputs?.BeforeCheckpointCopy,
                _testInputs?.BeforeCheckpointRemovals);
            CheckDeadline();
            var addresses = await ResolveListenerAsync(token, cancellationToken).ConfigureAwait(false);
            CheckDeadline();
            StartListener(parts, catalog.Id, addresses);
            lock (_stateLock)
            {
                CheckDeadline();
                BecomeReady();
                _persistenceSession = session;
                _store = store;
                _checkpoint = checkpoint;
                if (_testInputs?.DisableBackgroundMaintenance != true)
                {
                    _checkpointing = parts.Coordinator.StartOwnWork(() => checkpoint.RunWorkerAsync(_closing.Token));
                }

                // The check of the leadership and the rotation and retirement of the generations are no maintenance: the
                // first keeps a master from serving after it lost its store, the others keep the generations a child
                // stamps admitted and the receipts bounded.
                _watching = InstanceWorker.Start(parts.Coordinator.WatchStoreAsync);

                session = null;

                // A child can write before this: a fault that found no store set has left its release to this look.
                if (_lifecycle.Read().IsFaulted)
                {
                    ReleaseAfterFault();
                }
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
                // The close of this open joins it.
                _ = _listener?.StopAsync(abort: true);

                // Even if timer delivery or close notification is delayed, discard
                // immediately once the deadline or close has been observed.
                var release = cancellationToken.IsCancellationRequested || IsClosed || time.GetElapsedTime(started) >= _options.OpenTimeout
                    ? new CancellationToken(canceled: true)
                    : token;
                try
                {
                    await CloseSessionAsync(session, release, rest, time).ConfigureAwait(false);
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

    // The provider has the stored catalog read inside its open, before it advances the leadership number, so that a refused open
    // leaves the store as it was (ILatticePersistenceProvider.OpenAsync). A new store is not checked and gives no catalog here:
    // it has the candidate this open installed. Behind an open that was given up a check refuses, and a session is closed.
    private static Task<(ILatticePersistenceSession Session, (Guid Id, ulong History, DatabaseLayout Layout)? Stored)> OpenSessionAsync(
        ILatticePersistenceProvider provider, DurableCatalog? candidate, string name, uint nonce, CancellationToken end, TimeSpan rest,
        TimeProvider time)
    {
        return ProviderCall.MakeAsync(call => OpenAsync(call.Token), end, rest, time,
            late: static opened => opened.Session.CloseAsync(new CancellationToken(canceled: true)).AsTask());

        async Task<(ILatticePersistenceSession Session, (Guid Id, ulong History, DatabaseLayout Layout)? Stored)> OpenAsync(CancellationToken token)
        {
            (Guid Id, ulong History, DatabaseLayout Layout)? stored = null;
            var session = await provider.OpenAsync(candidate?.Bytes, Check, nonce, token).ConfigureAwait(false);
            return (session, stored);

            void Check(ReadOnlyMemory<byte> catalog)
            {
                token.ThrowIfCancellationRequested();
                stored = DurableCatalog.Read(catalog.Span, candidate, name);
            }
        }
    }

    private static Task CloseSessionAsync(ILatticePersistenceSession session, CancellationToken end, TimeSpan rest, TimeProvider time) =>
        ProviderCall.MakeAsync(async call =>
        {
            await session.CloseAsync(call.Token).ConfigureAwait(false);
            return true;
        }, end, rest, time);

    // The leaderships a store gave with an open, checked before anything relies on them: Unavailable when they break the rule
    // of LatticePersistenceHead.Leaderships or do not end with the one this open took.
    private static LeadershipLine LeadershipsOf(in LatticePersistenceHead head, uint nonce)
    {
        var given = head.Leaderships.Span;
        if (!given.IsEmpty && given[^1].StartSequence == head.Sequence && (uint)given[^1].Number == nonce
            && LeadershipLine.TryCreate(given) is { } leaderships)
        {
            return leaderships;
        }

        throw new LatticeException(LatticeErrorEnum.Unavailable,
            $"The durable store gave leaderships that break the rule of {nameof(LatticePersistenceHead)}.{nameof(LatticePersistenceHead.Leaderships)}.");
    }

    // After a fault, which the open can find under the state lock already: a Durable master lets its store go as soon as the
    // turn in progress and the checkpoint in progress end, or fail to, without waiting for the close, so that another master
    // can open the store at once. A call that was given up is not waited for. Nothing happens before the open has set the
    // store, which looks for itself then.
    private void ReleaseAfterFault()
    {
        lock (_stateLock)
        {
            if (_persistenceSession is not { } session)
            {
                return;
            }

            _endsSince ??= DeliveryTime.GetTimestamp();
            var store = _store!;
            var checkpoint = _checkpoint!;
            _releasing = InstanceWorker.Start(async () =>
            {
                try
                {
                    // Side by side: each waits for a call of its own to end or to be given up.
                    await Task.WhenAll(store.EndAsync(), checkpoint.StopAsync()).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    KeepFailure(exception);
                }

                await ReleaseLeadershipAsync(session).ConfigureAwait(false);
            });

            // Only now: a release that could not begin leaves the session to the close.
            _persistenceSession = null;
        }
    }

    // Releases the leadership within OpenTimeout, and discards the connection that held it after that; on the system clock
    // the deadline, armed once, may end up to a millisecond early. No token of a caller reaches it, so its end is no
    // cancellation to anyone who waits for the close. A provider that does not return then is waited for one attempt more, or
    // for what the calls before have left of two: so they all take OpenTimeout and two attempts at most.
    private async Task ReleaseLeadershipAsync(ILatticePersistenceSession session)
    {
        var attempt = _options.PersistenceAttemptTimeout;
        var left = attempt + attempt - DeliveryTime.GetElapsedTime(_endsSince!.Value);
        var rest = TimeSpan.FromTicks(Math.Clamp(left.Ticks, 0, attempt.Ticks));
        CancellationTokenSource? deadline = null;
        try
        {
            deadline = new CancellationTokenSource(_options.OpenTimeout, DeliveryTime);
        }
        catch (Exception exception)
        {
            // The release then has no time of its own: the provider discards its connection at once, within the attempt.
            KeepFailure(exception);
        }

        try
        {
            await CloseSessionAsync(session, deadline?.Token ?? new CancellationToken(canceled: true), rest, DeliveryTime).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable,
                $"The durable store did not confirm the release of its leadership within {_options.OpenTimeout}.", exception);
        }
        finally
        {
            deadline?.Dispose();
        }
    }
}
