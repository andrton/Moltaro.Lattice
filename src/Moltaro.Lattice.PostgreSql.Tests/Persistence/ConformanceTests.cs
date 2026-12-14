using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class ConformanceTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public Task Admission_preserves_ticks_and_a_duplicate_rolls_back_the_entire_group_including_state() =>
        ProviderWrites.AdmissionAsync(database.Provider("admission"));

    [PostgreSqlTheory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(31)]
    [InlineData(33)]
    public Task A_fingerprint_must_be_exactly_32_bytes(int length) =>
        ProviderWrites.FingerprintAsync(database.Provider($"fingerprint_{length}"), length);

    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public Task A_mixed_commit_assigns_one_position_per_success_and_returns_owned_receipts_and_exact_intervals() =>
        ProviderWrites.CommitAsync(database.Provider("mixed"));

    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public Task Wrong_counters_or_a_nonpending_member_roll_back_the_whole_transaction() =>
        ProviderWrites.RollbackAsync(database.Provider("rollback"));

    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public Task Already_cancelled_provider_calls_leave_the_store_untouched() =>
        ProviderWrites.CancelledAsync(database.Provider("cancel_attempt"));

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
