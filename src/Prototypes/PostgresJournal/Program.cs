using System.Buffers.Binary;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Prototypes.PostgresJournal;
using Npgsql;
using NpgsqlTypes;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4 || args[0] is not ("plain" or "prepared" or "call" or "read") ||
    !int.TryParse(args[1], out var lanes) || lanes < 1 ||
    !int.TryParse(args[2], out var bytes) || bytes < sizeof(long) ||
    !int.TryParse(args[3], out var amount) || amount < 1 || (args[0] == "read" && lanes != 1))
{
    throw new ArgumentException("Use plain|prepared|call LANES BYTES SECONDS or read 1 BYTES ROWS. Minimum 8 bytes.");
}

var mode = args[0];
var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES")
    ?? throw new InvalidOperationException("Set LATTICE_TEST_POSTGRES to a disposable local PostgreSQL 18 database."))
{
    Pooling = false,
    Multiplexing = false,
    Enlist = false,
    MaxAutoPrepare = 0,
    Timeout = 10,
    CommandTimeout = 120,
};
if (settings.Host is not ("127.0.0.1" or "localhost" or "::1"))
{
    throw new ArgumentException("Only a loopback PostgreSQL host is allowed.");
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

using var admin = new NpgsqlConnection(settings.ConnectionString);
admin.Open();
using (var check = new NpgsqlCommand("""
    SELECT current_setting('server_version_num')::integer / 10000 = 18
       AND current_setting('fsync') = 'on' AND current_setting('full_page_writes') = 'on'
       AND current_setting('synchronous_commit') = 'on'
    """, admin))
{
    if (check.ExecuteScalar() is not true)
    {
        throw new InvalidOperationException("Require PostgreSQL 18 with fsync, full_page_writes and synchronous_commit on.");
    }
}

Console.WriteLine($"case={mode} lanes={lanes} bytes={bytes} server={admin.ServerVersion} fsync=on full_page_writes=on synchronous_commit=on");
var schema = $"journal_{Guid.NewGuid():N}";
var table = $"{schema}.journal";
var template = new byte[bytes];
new Random(17).NextBytes(template);
Execute($"CREATE SCHEMA {schema}");
try
{
    Execute($"CREATE TABLE {table} (position bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, payload bytea NOT NULL)");
    var expected = mode == "read" ? Seed() : await WriteAsync(stop.Token);
    string[] methods = ["select", "sequential", "copy", "getbytes"];
    if (mode == "read")
    {
        foreach (var method in methods)
        {
            Read(method, expected, round: 0);
        }
    }

    var rounds = mode == "read" ? methods.Length : 1;
    for (var round = 1; round <= rounds; round++)
    {
        for (var slot = 0; slot < methods.Length; slot++)
        {
            Read(methods[(round - 1 + slot) % methods.Length], expected, round);
        }
    }
}
finally
{
    Execute($"DROP SCHEMA {schema} CASCADE");
}

void Execute(string sql)
{
    using var command = new NpgsqlCommand(sql, admin);
    command.ExecuteNonQuery();
}

async Task<long[]> WriteAsync(CancellationToken token)
{
    var sql = $"INSERT INTO {table} (payload) VALUES ($1) RETURNING position";
    if (mode == "call")
    {
        Execute($"""
            CREATE PROCEDURE {schema}.append(IN data bytea, OUT assigned bigint)
            LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO {table} (payload) VALUES (data) RETURNING position INTO assigned;
            END $$
            """);
        sql = $"CALL {schema}.append($1, NULL)";
    }

    var writers = Enumerable.Range(0, lanes)
        .Select(index => new Lane(index, settings.ConnectionString, template.ToArray())).ToArray();
    try
    {
        await Task.WhenAll(writers.Select(writer => writer.OpenAsync(sql, mode != "plain", token)));
        await RunAsync(1, timed: false);
        var warmup = writers.Sum(writer => writer.Count);
        var elapsed = await RunAsync(amount, timed: true);
        var latencies = writers.SelectMany(writer => writer.Latencies).ToArray();
        Array.Sort(latencies);
        var count = latencies.Length;
        if (count == 0)
        {
            throw new InvalidOperationException("No writes completed.");
        }

        double Percentile(double p) => latencies[(int)Math.Ceiling(count * p) - 1] * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"write warmup={warmup} confirmed={count} elapsed_s={elapsed:F6} confirmed/s={count / elapsed:F2} " +
            $"bytes/s={count * (double)bytes / elapsed:F2} p50_ms={Percentile(.50):F4} p95_ms={Percentile(.95):F4} p99_ms={Percentile(.99):F4}");

        var expected = new long[checked(warmup + count)];
        foreach (var writer in writers)
        {
            writer.RecordPositions(expected);
        }

        return expected;
    }
    finally
    {
        foreach (var writer in writers)
        {
            writer.Dispose();
        }
    }

    async Task<double> RunAsync(int seconds, bool timed)
    {
        var start = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = writers.Select(writer => writer.RunAsync(start.Task, seconds, timed, token)).ToArray();
        var started = Stopwatch.GetTimestamp();
        start.SetResult(started);
        var ends = await Task.WhenAll(runs);
        return Stopwatch.GetElapsedTime(started, ends.Max()).TotalSeconds;
    }
}

long[] Seed()
{
    var expected = new long[amount];
    var payload = template.ToArray();
    using var importer = admin.BeginBinaryImport($"COPY {table} (payload) FROM STDIN (FORMAT BINARY)");
    for (var index = 0; index < amount; index++)
    {
        stop.Token.ThrowIfCancellationRequested();
        expected[index] = index + 1;
        BinaryPrimitives.WriteInt64LittleEndian(payload, expected[index]);
        importer.StartRow();
        importer.Write(payload, NpgsqlDbType.Bytea);
    }

    importer.Complete();
    return expected;
}

void Read(string method, long[] expected, int round)
{
    // Include materialization and the same exact byte comparison in each timed pass.
    var sql = $"SELECT position, payload FROM {table} ORDER BY position";
    var count = 0;
    var before = round == 0 ? 0 : GC.GetAllocatedBytesForCurrentThread();
    var started = round == 0 ? 0 : Stopwatch.GetTimestamp();
    if (method == "copy")
    {
        using var export = admin.BeginBinaryExport($"COPY ({sql}) TO STDOUT (FORMAT BINARY)");
        while (export.StartRow() != -1)
        {
            Verify(export.Read<long>(), export.Read<byte[]>());
        }
    }
    else
    {
        using var command = new NpgsqlCommand(sql, admin);
        var behavior = method == "select" ? CommandBehavior.Default : CommandBehavior.SequentialAccess;
        using var reader = command.ExecuteReader(behavior);
        // Request one extra byte so an overlong field cannot pass as a valid prefix.
        var buffer = method == "getbytes" ? new byte[checked(bytes + 1)] : null;
        while (reader.Read())
        {
            var position = reader.GetInt64(0);
            if (buffer is null)
            {
                Verify(position, reader.GetFieldValue<byte[]>(1));
            }
            else
            {
                var length = (int)reader.GetBytes(1, 0, buffer, 0, buffer.Length);
                Verify(position, buffer.AsSpan(0, length));
            }
        }
    }

    if (count != expected.Length)
    {
        throw new InvalidDataException($"Expected {expected.Length} journal rows, received {count}.");
    }

    if (round > 0)
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"read={method} round={round} verified={count} elapsed_s={elapsed:F6} " +
            $"rows/s={count / elapsed:F2} MiB/s={count * (double)bytes / elapsed / 1048576:F2} allocated_bytes={allocated}");
    }

    void Verify(long position, ReadOnlySpan<byte> payload)
    {
        stop.Token.ThrowIfCancellationRequested();
        if (count >= expected.Length || position != count + 1 || payload.Length != bytes ||
            BinaryPrimitives.ReadInt64LittleEndian(payload) != expected[count] ||
            !payload[sizeof(long)..].SequenceEqual(template.AsSpan(sizeof(long))))
        {
            throw new InvalidDataException($"Invalid journal entry at position {position}.");
        }

        count++;
    }
}
