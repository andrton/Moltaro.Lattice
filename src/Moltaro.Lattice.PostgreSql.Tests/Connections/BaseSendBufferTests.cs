using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections;

// The connection of the base has a send buffer of its own size unless the connection string gives one, which then holds
// for every connection (docs/design/milestone-1-engine-contract.md, How a failure of the store ends). The metrics of the
// driver name the settings of the connection of each command.
public sealed class BaseSendBufferTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The size the driver takes for none given: the system chooses.
    private const int None = 0;

    [PostgreSqlTheory]
    [InlineData("own_buffer", None, new[] { None, 512 * 1024 })]
    [InlineData("given_small", 64 * 1024, new[] { 64 * 1024 })]
    [InlineData("given_large", 4 * 1024 * 1024, new[] { 4 * 1024 * 1024 })]
    public async Task The_connection_of_the_base_keeps_a_send_buffer_the_application_gives(string store, int given, int[] expected)
    {
        var seen = new ConcurrentDictionary<int, bool>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, listening) =>
        {
            if (instrument.Meter.Name == "Npgsql")
            {
                listening.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Value is string settings && settings.Contains($"Application Name={store}", StringComparison.Ordinal))
                {
                    seen.TryAdd(new NpgsqlConnectionStringBuilder(settings).SocketSendBufferSize, true);
                }
            }
        });
        listener.Start();
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = store, SocketSendBufferSize = given };

        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, store),
            (session, token) => StoreChange.SendAsync(session, "save", 1, token), create: true);

        Assert.Equal(expected, seen.Keys.Order());
    }
}
