using System.Buffers.Binary;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Moltaro.Lattice.Prototypes.PostgresJournal;
using Npgsql;
using NpgsqlTypes;

var setupStarted = Stopwatch.GetTimestamp();
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4 || args[0] is not ("plain" or "prepared" or "call" or "read" or "seed" or "scan") ||
    !int.TryParse(args[1], out var lanes) || lanes < 1 ||
    !int.TryParse(args[2], out var bytes) || bytes < sizeof(long) ||
    !int.TryParse(args[3], out var amount) || amount < 1 ||
    (args[0] is "read" or "seed" && lanes != 1) || (args[0] == "scan" && lanes > amount))
{
    throw new ArgumentException("Use plain|prepared|call LANES BYTES SECONDS, read|seed 1 BYTES ROWS or scan LANES BYTES ROWS. Minimum 8 bytes.");
}

var mode = args[0];
var schema = mode is "seed" or "scan"
    ? Environment.GetEnvironmentVariable("LATTICE_JOURNAL_SCHEMA") ?? ""
    : $"journal_{Guid.NewGuid():N}";
if (!Regex.IsMatch(schema, @"\Ajournal_[a-f0-9]{32}\z"))
{
    throw new ArgumentException("Set LATTICE_JOURNAL_SCHEMA to journal_ followed by 32 lowercase hex digits.");
}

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
var table = $"{schema}.journal";
var template = new byte[bytes];
new Random(17).NextBytes(template);
if (mode == "scan")
{
    await ScanAsync(stop.Token);
    return;
}

Execute($"CREATE SCHEMA {schema}");
try
{
    Execute($"CREATE TABLE {table} (position bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, payload bytea NOT NULL)");
    if (mode == "seed")
    {
        Seed();
        Console.WriteLine($"seeded={amount} schema={schema}");
        return;
    }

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
    if (mode != "seed")
    {
        Execute($"DROP SCHEMA {schema} CASCADE");
    }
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
    var expected = mode == "read" ? new long[amount] : Array.Empty<long>();
    var payload = template.ToArray();
    using var importer = admin.BeginBinaryImport($"COPY {table} (payload) FROM STDIN (FORMAT BINARY)");
    for (var index = 0; index < amount; index++)
    {
        stop.Token.ThrowIfCancellationRequested();
        var position = index + 1;
        if (expected.Length > 0)
        {
            expected[index] = position;
        }

        BinaryPrimitives.WriteInt64LittleEndian(payload, position);
        importer.StartRow();
        importer.Write(payload, NpgsqlDbType.Bytea);
    }

    if (importer.Complete() != (ulong)amount)
    {
        throw new InvalidDataException("PostgreSQL did not import the full journal.");
    }

    return expected;
}

async Task ScanAsync(CancellationToken token)
{
    var connections = new NpgsqlConnection[lanes];
    connections[0] = admin;
    try
    {
        for (var lane = 1; lane < lanes; lane++)
        {
            connections[lane] = new NpgsqlConnection(settings.ConnectionString);
        }

        await Task.WhenAll(connections.Skip(1).Select(connection => connection.OpenAsync(token)));
        var started = Stopwatch.GetTimestamp();
        var scans = connections.Select((connection, lane) => Task.Factory.StartNew(
            () => ScanRange(connection, lane), token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        var verified = (await Task.WhenAll(scans)).Sum();
        var finished = Stopwatch.GetTimestamp();
        var setup = Stopwatch.GetElapsedTime(setupStarted, started).TotalSeconds;
        var scan = Stopwatch.GetElapsedTime(started, finished).TotalSeconds;
        var total = setup + scan;
        var mib = verified * (double)bytes / 1048576;
        Console.WriteLine($"verified={verified} setup_s={setup:F6} scan_s={scan:F6} total_s={total:F6} " +
            $"rows/s={verified / scan:F2} MiB/s={mib / scan:F2} total_rows/s={verified / total:F2} total_MiB/s={mib / total:F2}");
    }
    finally
    {
        for (var lane = 1; lane < lanes; lane++)
        {
            connections[lane]?.Dispose();
        }
    }
}

long ScanRange(NpgsqlConnection connection, int lane)
{
    var first = (long)amount * lane / lanes + 1;
    var last = (long)amount * (lane + 1) / lanes;
    using var command = new NpgsqlCommand($"""
        SELECT position, payload FROM {table} WHERE position BETWEEN $1 AND $2 ORDER BY position
        """, connection);
    // Include unexpected rows outside the seeded interval in the edge scans.
    command.Parameters.AddWithValue(lane == 0 ? long.MinValue : first);
    command.Parameters.AddWithValue(lane == lanes - 1 ? long.MaxValue : last);
    using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
    var buffer = new byte[checked(bytes + 1)];
    var next = first;
    while (reader.Read())
    {
        var position = reader.GetInt64(0);
        VerifyEntry(position, GetPayload(reader, buffer), next, next);
        next++;
    }

    if (next != last + 1)
    {
        throw new InvalidDataException($"Expected positions {first} through {last}, received {next - first} rows.");
    }

    return next - first;
}

static ReadOnlySpan<byte> GetPayload(NpgsqlDataReader reader, byte[] buffer)
{
    // Request one extra byte so an overlong field cannot pass as a valid prefix.
    var length = (int)reader.GetBytes(1, 0, buffer, 0, buffer.Length);
    return buffer.AsSpan(0, length);
}

void VerifyEntry(long position, ReadOnlySpan<byte> payload, long expectedPosition, long tag)
{
    stop.Token.ThrowIfCancellationRequested();
    if (position != expectedPosition || payload.Length != bytes ||
        BinaryPrimitives.ReadInt64LittleEndian(payload) != tag ||
        !payload[sizeof(long)..].SequenceEqual(template.AsSpan(sizeof(long))))
    {
        throw new InvalidDataException($"Invalid journal entry at position {position}.");
    }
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
                Verify(position, GetPayload(reader, buffer));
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
        if (count >= expected.Length)
        {
            throw new InvalidDataException($"Unexpected journal entry at position {position}.");
        }

        VerifyEntry(position, payload, count + 1, expected[count]);
        count++;
    }
}
