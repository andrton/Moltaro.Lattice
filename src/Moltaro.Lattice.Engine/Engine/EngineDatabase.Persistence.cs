using Moltaro.Lattice.Engine.Persistence;

namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    // Startup owns the session inside the close barrier until it publishes Ready under
    // the state lock. Only then does the shared close take responsibility for release.
    private ILatticePersistenceSession? _persistenceSession;

    private async ValueTask OpenDurableAsync(ILatticePersistenceProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _barrier.Enter();
            var time = _testInputs?.DeliveryTime ?? TimeProvider.System;
            var started = time.GetTimestamp();
            using var deadline = new CancellationTokenSource(_options.OpenTimeout, time);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token, deadline.Token);
            var token = opening.Token;

            token.ThrowIfCancellationRequested();
            var candidate = DurableCatalog.Create(_options.Schema);
            CheckDeadline();
            var session = await provider.OpenAsync(candidate, token).ConfigureAwait(false);
            try
            {
                CheckDeadline();
                var catalog = DurableCatalog.Read(session.Catalog.Span, candidate);
                CheckDeadline();
                StartMaster(catalog.Schema, catalog.History, catalog.Id);
                lock (_stateLock)
                {
                    ObjectDisposedException.ThrowIf(_lifecycle.Read().IsClosed, this);
                    CheckDeadline();
                    BecomeReady();
                    _persistenceSession = session;
                }
            }
            catch
            {
                // A failed startup never gives its session to shared close. A concurrent
                // close cancels the same token and waits for this release at the barrier.
                if (time.GetElapsedTime(started) >= _options.OpenTimeout)
                {
                    deadline.Cancel();
                }

                if (_listener is not null)
                {
                    _aborting = _listener.StopAsync(abort: true);
                }

                try
                {
                    await session.CloseAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    // The provider must discard the connection even on failure. Report
                    // the earlier failure that prevented this instance becoming Ready.
                }

                throw;
            }

            // A timer callback can arrive late while synchronous schema and layout work
            // runs. Check elapsed time before handing off to the provider or the caller.
            void CheckDeadline()
            {
                token.ThrowIfCancellationRequested();
                if (time.GetElapsedTime(started) >= _options.OpenTimeout)
                {
                    throw new OperationCanceledException(token);
                }
            }
        }
        catch (Exception exception)
        {
            var closed = _lifecycle.Read().IsClosed;
            await CloseAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException || (closed && exception is ObjectDisposedException))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (closed)
                {
                    throw new OperationCanceledException(_closing.Token);
                }

                throw new LatticeException(LatticeErrorEnum.Unavailable,
                    $"The durable store could not be opened within {_options.OpenTimeout}.", exception);
            }

            throw;
        }
    }
}
