using System.Data;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// One connection of a store, which one call uses at a time. Every command goes to PostgreSQL through it, so that one place
// decides what the end of a call is worth (EndAsync). The caller makes the command without a connection. A batch may carry
// what the engine lent and returns with the driver. A command returns when its token fires, whatever the driver does: so the
// caller does not dispose it, after which Npgsql would not cancel it any more.
internal sealed class StoreConnection : IAsyncDisposable
{
    private readonly NpgsqlConnection _driver;

    // PostgreSQL warned that it gave up waiting for a synchronous standby. Never reset: the connection goes with the call.
    private bool _standbyMissed;

    // Set once the connection is let go; completes when the driver has ended it.
    private Task? _end;

    // The source file is what tells that warning: its text is translated, and its code stands for other warnings too. Some
    // builds for Windows name the file with its folders.
    private StoreConnection(NpgsqlConnection driver)
    {
        _driver = driver;
        driver.Notice += (_, warning) => _standbyMissed |= warning.Notice.File?.EndsWith("syncrep.c", StringComparison.Ordinal) == true;
    }

    // The server process of this connection. A process ID alone comes again after a restart, or on a standby that was
    // promoted, and could name a process of another master. The time is null when the role may not read it.
    public (int Id, DateTime? Started) Process { get; private set; }

    // Whether it can take a call: a connection that ended is known as such once a call has met its end.
    public bool IsOpen => _end is null && _driver.FullState == ConnectionState.Open;

    // A connection whose first command holds the statements of setup, each ended, and SessionSettings, in one round trip;
    // a pinned setting that the connection string contradicts is refused with InvalidConfiguration. Npgsql can wait
    // for an encryption negotiation reply until its own connection timeout and refuses Close while connecting: a
    // connection whose negotiation is cut short has run no SQL and is disposed once the negotiation ends.
    public static async ValueTask<StoreConnection> ConnectAsync(string connectionString, string setup, CancellationToken token)
    {
        var negotiation = OpenAsync(connectionString, token);
        NpgsqlConnection driver;
        try
        {
            driver = await negotiation.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            _ = DisposeAfterNegotiationAsync(negotiation);
            throw;
        }

        var opened = new StoreConnection(driver);
        try
        {
            var command = new NpgsqlCommand($"""
                SELECT pg_catalog.pg_is_in_recovery(), pid, backend_start
                FROM pg_catalog.pg_stat_get_activity(pg_catalog.pg_backend_pid());
                {setup} {SessionSettings.Apply}
                """);
            opened.Process = await opened.ReadAnswerAsync(command, static async (reader, driving) =>
            {
                await reader.ReadAsync(driving).ConfigureAwait(false);
                if (reader.GetBoolean(0))
                {
                    // It answers reads and gives the lock of a store, and may not show everything it has received.
                    throw new LatticeException(LatticeErrorEnum.Unavailable,
                        "The PostgreSQL server is in recovery, as a standby that is not promoted. A master leads only on a primary.");
                }

                (int, DateTime?) process = (reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
                await reader.NextResultAsync(driving).ConfigureAwait(false);
                return await reader.ReadAsync(driving).ConfigureAwait(false)
                    ? throw SessionSettings.Refusal(reader.GetString(0), reader.GetString(1), reader.GetString(2))
                    : process;
            }, token).ConfigureAwait(false);
            return opened;
        }
        catch
        {
            opened.LetGo();
            throw;
        }
    }

    // A command whose answer has no rows to read.
    public Task ExecuteAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Connection = _driver;
        return AnswerAsync(command.ExecuteNonQueryAsync, token);
    }

    // Sends a batch, whose statements return no row, in one round trip, and with reportProgress reports each statement that
    // completed (ReadEachAsync).
    public ValueTask ExecuteAsync(NpgsqlBatch batch, Action? reportProgress, CancellationToken token)
    {
        batch.Connection = _driver;
        return EndAsync(ReadEachAsync(batch, reportProgress, token), token);
    }

    // Reads the whole answer of a statement (ReadAsync), with the token that read is given.
    public Task<T> ReadAnswerAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, CancellationToken, Task<T>> read, CancellationToken token)
    {
        command.Connection = _driver;
        return AnswerAsync(driving => ReadAsync(command, read, driving), token);
    }

    // The first value of the first row; null without a row.
    public Task<object?> ReadScalarAsync(NpgsqlCommand command, CancellationToken token) =>
        ReadAnswerAsync(command, static async (reader, driving) =>
            await reader.ReadAsync(driving).ConfigureAwait(false) ? reader.GetValue(0) : null, token);

    // A statement or a COMMIT that changes the store and stands alone: the first value it returns, null without a row. An
    // ERROR, by which PostgreSQL rolled the change back, reaches the caller. After every other end the change may have
    // committed: the connection is dropped and the outcome is unknown. A caller that sends a change by another member has to
    // decide that itself (RolledBackAsync).
    public async Task<object?> ChangeAsync(NpgsqlCommand change, CancellationToken token)
    {
        var answer = ReadScalarAsync(change, token);
        await EndChangeAsync(answer).ConfigureAwait(false);
        return await answer.ConfigureAwait(false);
    }

    // The same for a whole transaction. After an ERROR the caller ends it, or drops the connection.
    public Task ChangeAsync(NpgsqlBatch transaction, CancellationToken token) =>
        EndChangeAsync(ExecuteAsync(transaction, reportProgress: null, token).AsTask());

    // For an answer that the caller of the session consumes row by row; FinishReadAsync ends it.
    public async ValueTask<NpgsqlDataReader> StartReadAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Connection = _driver;
        var started = command.ExecuteReaderAsync(token);
        await EndAsync(started, token).ConfigureAwait(false);
        return await started.ConfigureAwait(false);
    }

    public async ValueTask FinishReadAsync(NpgsqlDataReader reader, CancellationToken token)
    {
        try
        {
            await EndAsync(ReadRestAsync(reader, token), token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller has what it read, or a failure of its own. Npgsql closes the reader with a connection that ended,
            // and a call on it then throws. A connection that ends here is found by its next use.
        }
    }

    // Ends the transaction of a batch that failed and returns the error by which PostgreSQL rolled it back, or null when it
    // may have committed: the three kinds of error in docs/design/milestone-1-engine-contract.md, How a failure of the store
    // ends. The error is thrown alone or, behind error barriers, as the first of those Npgsql gathers from the statements
    // after it. A connection that did not end the transaction is discarded, and PostgreSQL then rolls back what has not
    // reached its COMMIT; the next call that needs the connection finds it ended.
    public async ValueTask<PostgresException?> RolledBackAsync(NpgsqlBatch batch, Exception failure, CancellationToken token)
    {
        var first = failure is NpgsqlException { InnerException: AggregateException { InnerExceptions: [var cause, ..] } } ? cause : failure;
        var error = first as PostgresException;
        if (error is not { InvariantSeverity: "ERROR", BatchCommand: { } failed })
        {
            LetGo();
            return null;
        }

        try
        {
            // One that is let go already, since the token fired, takes no command.
            if (IsOpen)
            {
                var rollback = new NpgsqlCommand("ROLLBACK");
                await ExecuteAsync(rollback, token).ConfigureAwait(false);
                return error;
            }
        }
        catch (Exception)
        {
            LetGo();
        }

        return ReferenceEquals(failed, batch.BatchCommands[^1]) ? null : error;
    }

    // Frees the store at once. A dropped connection frees it only when its server process ends, a moment later.
    public async ValueTask UnlockAsync(CancellationToken token)
    {
        var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all()");
        await ExecuteAsync(release, token).ConfigureAwait(false);
    }

    // Ends the connection behind the caller.
    public void LetGo() => _ = EndAfterAsync(Task.CompletedTask);

    // Ends the connection and waits for that, also when it was let go before.
    public ValueTask DisposeAsync() => new(EndAfterAsync(Task.CompletedTask));

    // The outcome of a commit that is not confirmed and that PostgreSQL did not roll back either; the cause itself when it
    // says so already.
    public static LatticeException Unconfirmed(Exception? cause) =>
        cause is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome } unconfirmed
            ? unconfirmed
            : new(LatticeErrorEnum.IndeterminateOutcome,
                "PostgreSQL did not confirm a commit. If it waits for a synchronous standby, that standby may be away.", cause);

    private async Task EndChangeAsync(Task change)
    {
        try
        {
            await change.ConfigureAwait(false);
        }
        catch (Exception error) when (error is not PostgresException { InvariantSeverity: "ERROR" })
        {
            LetGo();
            throw Unconfirmed(error);
        }
    }

    // The answer of a command. The driver has a token of its own: it sends its cancel request on the thread that fires a token,
    // and holds that thread until the request has its answer. After the token of the caller the driver goes on with the
    // command behind it, and the connection ends once it is done.
    private async Task<T> AnswerAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var driving = new CancellationTokenSource();
        var answer = send(driving.Token);
        await ((Task)answer.WaitAsync(token)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!answer.IsCompleted)
        {
            _ = EndAfterAsync(answer);
            _ = CancelAsync(driving);
            throw new OperationCanceledException(token);
        }

        await EndAsync(answer, token).ConfigureAwait(false);
        return await answer.ConfigureAwait(false);

        // What the driver throws at its token reaches nobody, also not as an exception that nobody observed.
        static async Task CancelAsync(CancellationTokenSource driving) =>
            await driving.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // The end of every call. An answer counts only when the token has not fired and PostgreSQL did not give up waiting for a
    // synchronous standby. Otherwise the connection is dropped: the cancel request of a token that fired can reach the server
    // later and end what runs there then, and a commit whose wait was given up stands on this server alone.
    private async ValueTask EndAsync(Task call, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            await call.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        if (_standbyMissed || token.IsCancellationRequested)
        {
            LetGo();
            failure = _standbyMissed ? Unconfirmed(failure) : failure ?? new OperationCanceledException(token);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    // Every batch is read here, and no statement of one returns a row (docs/design/milestone-1-engine-contract.md, "How a failure
    // of the store ends"). The reader stops at each statement that returns columns, as every one that carries data does.
    private static async Task ReadEachAsync(NpgsqlBatch batch, Action? reportProgress, CancellationToken token)
    {
        // For a call that fails before the end: the disposal of the reader then reads what is left, without the token.
        await using var ending = token.Register(batch.Cancel);
        await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
        do
        {
            if (reader.HasRows)
            {
                throw new InvalidOperationException("A statement of a batch returned a row.");
            }

            reportProgress?.Invoke();
        }
        while (await reader.NextResultAsync(token).ConfigureAwait(false));
    }

    // The last message of an answer says that the server is done, which for a statement alone is its commit. Npgsql would read
    // it when the reader is disposed, without the token, and would keep a failure there to itself.
    private static async Task<T> ReadAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, CancellationToken, Task<T>> read,
        CancellationToken token)
    {
        // For a read that fails before the end: the disposal of the reader then reads what is left.
        await using var ending = token.Register(command.Cancel);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var answer = await read(reader, token).ConfigureAwait(false);
        await reader.NextResultAsync(token).ConfigureAwait(false);
        return answer;
    }

    // Much may be unread. The disposal of the reader would read it without the token, for as long as a silent network lasts.
    private static async Task ReadRestAsync(NpgsqlDataReader reader, CancellationToken token)
    {
        await using (reader.ConfigureAwait(false))
        {
            await reader.NextResultAsync(token).ConfigureAwait(false);
        }
    }

    // Windows refuses one connect in a round of its ports, as a system out of buffers or as an address in use, and gives the next
    // socket a port (docs/design/milestone-1-engine-contract.md, "Where it listens"): so the driver is asked once more, at once,
    // by a string of its own. By the first one it would pass over the refused host, which it takes for offline for a while.
    private static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken token)
    {
        try
        {
            return await OpenOnceAsync(connectionString, token).ConfigureAwait(false);
        }
        catch (NpgsqlException failure) when (HoldsRefusedPort(failure))
        {
            var again = new NpgsqlConnectionStringBuilder(connectionString) { HostRecheckSeconds = 0 };
            return await OpenOnceAsync(again.ConnectionString, token).ConfigureAwait(false);
        }
    }

    // The connection is the caller's once it is open, and is disposed here when it does not open.
    private static async Task<NpgsqlConnection> OpenOnceAsync(string connectionString, CancellationToken token)
    {
        var driver = new NpgsqlConnection(connectionString);
        try
        {
            await driver.OpenAsync(token).ConfigureAwait(false);
            return driver;
        }
        catch
        {
            await driver.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // With several hosts the driver gives one failure for each it asked.
    private static bool HoldsRefusedPort(Exception? failure) => failure switch
    {
        null => false,
        SocketException error => error.SocketErrorCode is SocketError.NoBufferSpaceAvailable or SocketError.AddressAlreadyInUse,
        AggregateException several => several.InnerExceptions.Any(HoldsRefusedPort),
        _ => HoldsRefusedPort(failure.InnerException),
    };

    // A negotiation that failed has disposed its connection.
    private static async Task DisposeAfterNegotiationAsync(Task<NpgsqlConnection> negotiation)
    {
        await ((Task)negotiation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (negotiation.IsCompletedSuccessfully)
        {
            await negotiation.Result.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // The end of the connection, which the first caller begins: once the driver is done with a call, whose failure is told to
    // nobody. On a thread of the pool: Npgsql holds whoever ends a connection until a cancel request it has sent is answered.
    private Task EndAfterAsync(Task call)
    {
        return _end ??= EndDriverAsync();

        async Task EndDriverAsync()
        {
            await call.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
            await _driver.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
