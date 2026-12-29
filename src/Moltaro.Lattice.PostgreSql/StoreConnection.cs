using System.Data;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// One connection of a store. Every command goes to PostgreSQL through it, so that one place decides how a call ends. The
// caller makes the command without a connection and disposes it.
internal sealed class StoreConnection : IAsyncDisposable
{
    private readonly NpgsqlConnection _driver;

    private StoreConnection(NpgsqlConnection driver) => _driver = driver;

    // Whether it can take a call: a connection that ended is known as such once a call has met its end.
    public bool IsOpen => _driver.FullState == ConnectionState.Open;

    // A connection whose first command holds the statements of setup, each ended, and SessionSettings, in one round trip;
    // a pinned setting that the connection string contradicts is refused with InvalidConfiguration. Npgsql can wait
    // for an encryption negotiation reply until its own connection timeout and refuses Close while connecting: a
    // connection whose negotiation is cut short has run no SQL and is disposed once the negotiation ends.
    public static async ValueTask<StoreConnection> ConnectAsync(string connectionString, string setup, CancellationToken token)
    {
        var driver = new NpgsqlConnection(connectionString);
        Task? negotiation = null;
        try
        {
            negotiation = driver.OpenAsync(token);
            await negotiation.WaitAsync(token).ConfigureAwait(false);
            negotiation = null;
            var opened = new StoreConnection(driver);
            await using var command = new NpgsqlCommand($"{setup} {SessionSettings.Apply}");
            var conflict = await opened.ReadAnswerAsync(command, async conflicts => await conflicts.ReadAsync(token).ConfigureAwait(false)
                ? SessionSettings.Refusal(conflicts.GetString(0), conflicts.GetString(1), conflicts.GetString(2))
                : null, token).ConfigureAwait(false);
            return conflict is null ? opened : throw conflict;
        }
        catch
        {
            if (negotiation is null)
            {
                await driver.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = DisposeAfterNegotiationAsync(negotiation, driver);
            }

            throw;
        }
    }

    // A command whose answer has no rows to read.
    public async ValueTask ExecuteAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Connection = _driver;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // Sends a batch in one round trip. With reportProgress the reader stops at each statement that returns rows, as every
    // statement that carries data does, and reports progress. Npgsql reads the failures behind an error barrier without a
    // word to the caller and cannot stop sending; the streams of the payload go on reporting meanwhile (ProgressStream).
    public async ValueTask ExecuteAsync(NpgsqlBatch batch, Action? reportProgress, CancellationToken token)
    {
        batch.Connection = _driver;
        if (reportProgress is null)
        {
            await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return;
        }

        // The registration of Npgsql on the token ends once it has read an error, although it reads on after it.
        await using var ending = token.Register(batch.Cancel);
        await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
        do
        {
            reportProgress();
        }
        while (await reader.NextResultAsync(token).ConfigureAwait(false));
    }

    // Reads the whole answer of a statement under the token of its call. Its last message says that the server is done, which
    // for a statement alone is its commit. Npgsql would read it when the reader is disposed, without the token, and would keep
    // a failure there to itself.
    public async Task<T> ReadAnswerAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, Task<T>> read, CancellationToken token)
    {
        command.Connection = _driver;

        // For a read that fails before the end: the disposal of the reader then reads what is left.
        await using var ending = token.Register(command.Cancel);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var answer = await read(reader).ConfigureAwait(false);
        await reader.NextResultAsync(token).ConfigureAwait(false);
        return answer;
    }

    // The first value of the first row; null without a row.
    public Task<object?> ReadScalarAsync(NpgsqlCommand command, CancellationToken token) =>
        ReadAnswerAsync(command, async reader => await reader.ReadAsync(token).ConfigureAwait(false) ? reader.GetValue(0) : null, token);

    // For an answer that the caller of the session consumes row by row; FinishReadAsync ends it.
    public async ValueTask<NpgsqlDataReader> StartReadAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Connection = _driver;
        return await command.ExecuteReaderAsync(token).ConfigureAwait(false);
    }

    // The end of a read that may be left with much unread: reads the rest under the token first, which the disposal of
    // the reader would do without one, for as long as a silent network lasts.
    public static async ValueTask FinishReadAsync(NpgsqlDataReader reader, CancellationToken token)
    {
        try
        {
            await using (reader.ConfigureAwait(false))
            {
                await reader.NextResultAsync(token).ConfigureAwait(false);
            }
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
            await DisposeAsync().ConfigureAwait(false);
            return null;
        }

        try
        {
            await using var rollback = new NpgsqlCommand("ROLLBACK");
            await ExecuteAsync(rollback, token).ConfigureAwait(false);
            return error;
        }
        catch (Exception)
        {
            await DisposeAsync().ConfigureAwait(false);
            return ReferenceEquals(failed, batch.BatchCommands[^1]) ? null : error;
        }
    }

    // Frees the store at once. A dropped connection frees it only when its server process ends, a moment later.
    public async ValueTask UnlockAsync(CancellationToken token)
    {
        await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all()");
        await ExecuteAsync(release, token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _driver.DisposeAsync();

    private static async Task DisposeAfterNegotiationAsync(Task negotiation, NpgsqlConnection driver)
    {
        await negotiation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await driver.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
