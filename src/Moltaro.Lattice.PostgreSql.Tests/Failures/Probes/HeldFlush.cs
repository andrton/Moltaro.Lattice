using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Holds the server where commits are written to the disk. A backend syncs the log of the server under one lock, and the
// one of this class is stopped there, by the server itself and by a signal (kill -STOP). Every other commit then waits for
// that lock, with its record in the log, where it can no longer roll back. It takes a superuser and a server on Linux. Every
// other use of the server waits too, so its tests run alone (HeldServerCollection).
internal sealed class HeldFlush : IAsyncDisposable
{
    // The server lets the backend go on by itself after this, whatever becomes of the test.
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    private readonly NpgsqlConnection _holder;

    private readonly NpgsqlConnection _observer;

    // The commits of the holder, one after another, each of them in a sync for most of its time.
    private Task _commits = Task.CompletedTask;

    private HeldFlush(string connectionString)
    {
        // Without a pool: the holder is ended, and serves nobody after it.
        var options = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        _holder = new NpgsqlConnection(options);
        _observer = new NpgsqlConnection(options);
    }

    public static async Task<HeldFlush> TakeAsync(string connectionString)
    {
        var held = new HeldFlush(connectionString);
        try
        {
            await SystemPort.AskAsync(() => held._holder.OpenAsync(TestContext.Current.CancellationToken));
            await SystemPort.AskAsync(() => held._observer.OpenAsync(TestContext.Current.CancellationToken));

            // For a holder whose test has gone.
            await ExecuteAsync(held._holder, "SET statement_timeout = '2min'");
            held._commits = ExecuteAsync(held._holder,
                "DO $$ BEGIN LOOP PERFORM pg_logical_emit_message(true, 'held', ''); COMMIT; END LOOP; END $$");
            await Eventually.HoldsAsync(held.TryTakeAsync, "The server did not stop a commit in its sync of the log.");
            return held;
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }
    }

    // True while the commit of the backend waits for the lock, which it does until this lets go.
    public Task<bool> HoldsAsync(int backend, CancellationToken cancellationToken) => WaitsForAsync(backend, "walwrite", "LWLock", cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (!_commits.IsCompleted)
        {
            await ExecuteAsync(_observer, $"SELECT pg_terminate_backend({_holder.ProcessID})");
            await SignalAsync($"kill -CONT {_holder.ProcessID}");
            await Eventually.EndsAsync(_commits);
        }

        await _holder.DisposeAsync();
        await _observer.DisposeAsync();
    }

    // What a stopped backend waits for stays as it was: one stopped in its sync has the lock, and any other goes on. One
    // stopped with a lock that the look at it needs keeps the look until the server lets it go on, and that look says nothing.
    private async Task<bool> TryTakeAsync(CancellationToken cancellationToken)
    {
        var holder = _holder.ProcessID;
        var sent = Stopwatch.GetTimestamp();
        await SignalAsync(string.Create(CultureInfo.InvariantCulture, $"kill -STOP {holder}; (sleep {Longest.TotalSeconds}; kill -CONT {holder}) > /dev/null 2>&1 &"));
        if (await WaitsForAsync(holder, "walsync", "IO", cancellationToken) && Stopwatch.GetElapsedTime(sent) < Longest / 2)
        {
            return true;
        }

        await SignalAsync($"kill -CONT {holder}");
        return false;
    }

    // PostgreSQL 17 changed the case of these names.
    private async Task<bool> WaitsForAsync(int backend, string name, string type, CancellationToken cancellationToken)
    {
        await using var waiting = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = {backend} AND wait_event_type = '{type}' AND lower(wait_event) = '{name}')", _observer);
        return await waiting.ExecuteScalarAsync(cancellationToken) is true;
    }

    // The server runs the command. COPY needs it to read what it is given.
    private Task SignalAsync(string command) => ExecuteAsync(_observer, $"COPY (SELECT) TO PROGRAM 'cat > /dev/null; {command}'");

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
