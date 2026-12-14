using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class ConformanceTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public Task A_session_owns_its_bytes_and_the_original_catalog_survives_reopen() =>
        ProviderConformance.InitializeAndReadBackAsync(database.Provider("catalog"));

    [PostgreSqlFact]
    public Task Only_one_initializer_gets_leadership_and_installs_its_catalog() =>
        ProviderConformance.RaceInitializersAsync(database.Provider("race"), "race");

    [PostgreSqlFact]
    public Task An_already_cancelled_close_releases_leadership() =>
        ProviderConformance.CancelledCloseAsync(database.Provider("cancel_close"));

    [PostgreSqlFact]
    public async Task The_provider_reports_an_unreachable_store()
    {
        using var port = new ClosedPort();
        await ProviderConformance.UnreachableAsync(PostgreSqlDatabase.At(port.Address));
    }

    [PostgreSqlFact]
    public async Task The_provider_honors_cancellation_while_waiting_for_the_server()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource();
        var address = new Uri($"lattice://{listener.LocalEndpoint}");
        var opening = PostgreSqlDatabase.At(address).OpenAsync(null, cancellation.Token).AsTask();
        using var connected = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
