using System.Buffers.Binary;
using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.Prototypes.PostgresJournal;

// Each lane owns its connection and reuses a single parameter buffer only after
// the previous autocommit has been acknowledged. Identity order can differ from
// commit order across lanes, so retain every returned position for replay.
internal sealed class Lane(int number, string connectionString, byte[] payload) : IDisposable
{
    private readonly NpgsqlConnection _connection = new(connectionString);
    private readonly NpgsqlCommand _command = new();
    private readonly List<long> _positions = [];

    public List<long> Latencies { get; } = [];
    public int Count => _positions.Count;

    public async Task OpenAsync(string sql, bool prepare, CancellationToken token)
    {
        await _connection.OpenAsync(token);
        await using var check = new NpgsqlCommand("SHOW synchronous_commit", _connection);
        if (await check.ExecuteScalarAsync(token) is not "on")
        {
            throw new InvalidOperationException("Every lane requires synchronous_commit=on.");
        }

        _command.Connection = _connection;
        _command.CommandText = sql;
        _command.Parameters.AddWithValue(NpgsqlDbType.Bytea, payload);
        if (prepare)
        {
            await _command.PrepareAsync(token);
        }
    }

    public async Task<long> RunAsync(Task<long> start, int seconds, bool timed, CancellationToken token)
    {
        var started = await start;
        var end = started + seconds * Stopwatch.Frequency;
        var completed = started;
        while (Stopwatch.GetTimestamp() < end)
        {
            BinaryPrimitives.WriteInt64LittleEndian(payload, Tag(_positions.Count));
            var before = Stopwatch.GetTimestamp();
            var position = (long)(await _command.ExecuteScalarAsync(token))!;
            completed = Stopwatch.GetTimestamp();
            _positions.Add(position);
            if (timed)
            {
                Latencies.Add(completed - before);
            }
        }

        return completed;
    }

    public void RecordPositions(long[] expected)
    {
        for (var index = 0; index < _positions.Count; index++)
        {
            var position = _positions[index];
            if (position < 1 || position > expected.Length || expected[position - 1] != 0)
            {
                throw new InvalidDataException($"Invalid or repeated position {position}.");
            }

            expected[position - 1] = Tag(index);
        }
    }

    private long Tag(int index) => ((long)number << 32) + index + 1;

    public void Dispose()
    {
        _command.Dispose();
        _connection.Dispose();
    }
}
