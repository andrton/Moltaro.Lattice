using System.Diagnostics.Metrics;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// What the driver tells of the connections whose connection string has the settings given, on the thread on which it happens:
// each command that begins (1) or ends (-1), and the bytes of each message or group of them that it has sent
// (NpgsqlDataReader.Cleanup and NpgsqlWriteBuffer.Flush in Npgsql 10.0.3).
internal sealed class DriverMetrics : IDisposable
{
    private const string Commands = "db.client.operation.npgsql.executing";
    private const string Bytes = "db.client.operation.npgsql.bytes_written";

    private readonly MeterListener _listener = new();
    private readonly string _settings;

    public DriverMetrics(string settings, Action<int> executing, Action<long> written)
    {
        _settings = settings;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name is Commands or Bytes)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<int>((_, change, tags, _) => Tell(executing, change, tags));
        _listener.SetMeasurementEventCallback<long>((_, bytes, tags, _) => Tell(written, bytes, tags));
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    // The driver names a connection by its connection string, without the password.
    private void Tell<T>(Action<T> told, T measured, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Value is string name && name.Contains(_settings, StringComparison.Ordinal))
            {
                told(measured);
                return;
            }
        }
    }
}
