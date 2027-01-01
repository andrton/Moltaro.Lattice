using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// The turns of the maintenance connection, one at a time: a save, a move with its removal of partitions, a read of the
// journal for the base, and the creation of partitions ahead. A turn ends with its call or, when that is given up, at its
// token. The connection goes with such a call, and the next turn opens one of its own, which shuts out what the call can
// still do in the store (Count).
internal sealed partial class PostgreSqlSession
{
    // How long a statement on the maintenance connection waits for a lock before it gives up, so that a
    // lock another session holds on the journal or the base delays a checkpoint or the creation of a
    // partition, never a commit: no call of an application waits for that connection.
    private const string MaintenanceLockTimeout = "1s";

    // The send buffer of the maintenance connection when the connection string gives none. A save is silent at its end
    // until the store has taken what the system still holds of it, up to 4 MiB on Linux when nothing limits it. With this
    // value the silence was 2.5 s at 0.4 MiB/s, the slowest path that carries a statement in the default
    // PersistenceAttemptTimeout of 5 s.
    private const int MaintenanceSendBuffer = 512 * 1024;

    private readonly string _maintenanceConnectionString = WithSendBuffer(connectionString);

    private readonly SemaphoreSlim _maintaining = new(1, 1);

    // Under _gate: idle between two turns. None while a turn has it, and none after a failure.
    private StoreConnection? _maintenance;

    // Under _gate, for the close: completes once the connections that turns ended with and did not give back have ended. That of
    // a save given up comes here only once its call has returned; one that its turn replaced, or that was cut while it was
    // opened, never does. The close does not wait for those, and none of them holds the lock of the store.
    private Task _maintenanceEnding = Task.CompletedTask;

    private async ValueTask<MaintenanceTurn> MaintainAsync(CancellationToken token)
    {
        await _maintaining.WaitAsync(token).ConfigureAwait(false);
        return new MaintenanceTurn(this, token);
    }

    // For the close, after the last turn. What has not ended when the token fires ends behind it: these connections hold no lock
    // of the store.
    private async ValueTask EndMaintenanceAsync(CancellationToken token)
    {
        Task ending;
        lock (_gate)
        {
            if (_maintenance is { } idle)
            {
                _maintenance = null;
                _maintenanceEnding = Ending(_maintenanceEnding, idle);
            }

            ending = _maintenanceEnding;
        }

        await ending.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static string WithSendBuffer(string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (settings.SocketSendBufferSize == 0)
        {
            settings.SocketSendBufferSize = MaintenanceSendBuffer;
        }

        return settings.ConnectionString;
    }

    private sealed class MaintenanceTurn : IDisposable
    {
        private readonly PostgreSqlSession _session;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _atToken;

        // The call's alone, and none once it is given back: End leaves it here when the token has fired.
        private StoreConnection? _connection;

        // Under the lock of the session.
        private bool _over;

        public MaintenanceTurn(PostgreSqlSession session, CancellationToken token)
        {
            _session = session;
            _token = token;
            lock (session._gate)
            {
                if (!token.IsCancellationRequested)
                {
                    (_connection, session._maintenance) = (session._maintenance, null);
                }
            }

            _atToken = token.UnsafeRegister(static state => ((MaintenanceTurn)state!).End(), this);
        }

        // The connection of the turn, opened when there is none.
        public async ValueTask<StoreConnection> ConnectAsync()
        {
            if (_connection is { IsOpen: true } open)
            {
                return open;
            }

            LetGo();
            try
            {
                _connection = await StoreConnection.ConnectAsync(_session._maintenanceConnectionString,
                    $"SET lock_timeout = '{MaintenanceLockTimeout}';", _token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _token.ThrowIfCancellationRequested();
                throw Unavailable("Could not connect to the PostgreSQL store for its base.", error);
            }

            try
            {
                await _session.CountConnectionAsync(_connection, _token).ConfigureAwait(false);
                return _connection;
            }
            catch (Exception error)
            {
                LetGo();
                if (error is PostgresException)
                {
                    throw Unavailable("Could not count the new connection for the PostgreSQL base.", error);
                }

                throw;
            }
        }

        // After a failure: the next use connects again.
        public void LetGo() => _connection?.LetGo();

        public void Dispose()
        {
            _atToken.Unregister();
            End();
            if (_connection is { } left)
            {
                lock (_session._gate)
                {
                    _session._maintenanceEnding = Ending(_session._maintenanceEnding, left);
                }
            }
        }

        // Once, at the token or at the end of the call, whichever comes first.
        private void End()
        {
            lock (_session._gate)
            {
                if (_over)
                {
                    return;
                }

                _over = true;
                if (!_token.IsCancellationRequested && _connection is { IsOpen: true } idle)
                {
                    _session._maintenance = idle;
                    _connection = null;
                }
            }

            _session._maintaining.Release();
        }
    }
}
