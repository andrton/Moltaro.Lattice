using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class ConformanceTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public Task An_empty_group_replaces_only_the_state_and_an_existing_receipt_rolls_back_the_entire_group() =>
        ProviderWrites.StateAsync(database.Provider("admission"));

    [PostgreSqlTheory]
    [InlineData(31)]
    [InlineData(33)]
    public Task A_fingerprint_must_be_exactly_32_bytes(int length) =>
        ProviderWrites.FingerprintAsync(database.Provider($"fingerprint_{length}"), length);

    [PostgreSqlFact]
    public Task A_mixed_commit_assigns_one_position_per_success_and_returns_owned_receipts_and_exact_intervals() =>
        ProviderWrites.CommitAsync(database.Provider("mixed"));

    [PostgreSqlFact]
    public Task A_commit_on_the_same_session_completes_while_a_journal_read_is_held_open_and_the_read_returns_its_interval_in_order_without_gaps() =>
        ProviderWrites.CommitDuringReadAsync(database.Provider("read_during_commit"));

    [PostgreSqlFact]
    public Task Wrong_counters_a_duplicate_or_an_existing_receipt_roll_back_the_whole_transaction() =>
        ProviderWrites.RollbackAsync(database.Provider("rollback"));

    [PostgreSqlFact]
    public Task Already_cancelled_provider_calls_leave_the_store_untouched() =>
        ProviderWrites.CancelledAsync(database.Provider("cancel_attempt"));

    [PostgreSqlFact]
    public Task A_session_reports_a_definite_rejection_an_unknown_outcome_and_the_loss_of_leadership_and_takes_back_only_its_own_number() =>
        ProviderFailures.KindsAsync(database.Provider("failure_kinds"), () => database.EndLeadershipAsync("failure_kinds"));

    [PostgreSqlFact]
    public Task One_lookup_returns_a_receipt_or_null_for_each_operation_in_the_order_asked_also_for_none_for_one_asked_twice_and_for_more_than_a_group_has() =>
        ProviderReceipts.LookupAsync(database.Provider("receipt_lookup"));

    [PostgreSqlFact]
    public Task Receipts_go_through_the_retired_generation_and_never_above_it_at_most_the_limit_at_a_time() =>
        ProviderReceipts.RemovalAsync(database.Provider("receipt_removal"));

    [PostgreSqlFact]
    public Task A_session_that_lost_its_leadership_removes_no_receipt_and_reports_LeadershipLost() =>
        ProviderReceipts.LostLeadershipAsync(database.Provider("receipt_leadership"), () => database.EndLeadershipAsync("receipt_leadership"));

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
    public Task The_check_of_the_stored_catalog_is_called_once_for_an_existing_store_and_its_refusal_leaves_the_store_and_its_leadership_number_as_they_were() =>
        ProviderConformance.CatalogCheckAsync(database.Provider("catalog_check"), () => database.LeadershipNumberAsync("catalog_check"));

    [PostgreSqlFact]
    public Task Each_open_gives_the_line_of_the_leaderships_that_wrote_with_its_own_as_the_last_entry() =>
        ProviderLeaderships.LineAsync(database.Provider("leaderships"));

    [PostgreSqlFact]
    public async Task The_provider_reports_an_unreachable_store()
    {
        using var port = new ClosedPort();
        await ProviderConformance.UnreachableAsync(PostgreSqlDatabase.At(port.Address));
    }

    [PostgreSqlFact]
    public async Task The_provider_honors_cancellation_while_waiting_for_the_server()
    {
        using var listener = new System.Net.Sockets.TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(listener.Start);
        using var cancellation = new CancellationTokenSource();
        var address = new Uri($"lattice://{listener.LocalEndpoint}");
        var opening = PostgreSqlDatabase.At(address).OpenAsync(null, AnyCatalog.Accepted, 0, cancellation.Token).AsTask();
        using var connected = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [PostgreSqlFact]
    public Task A_saved_base_keeps_one_row_per_type_and_key_and_its_position_reopens_with_its_state() =>
        ProviderBase.SaveReadAndMoveAsync(database.Provider("saved_base"));

    [PostgreSqlFact]
    public Task A_base_position_never_moves_back_nor_past_the_committed_sequence() =>
        ProviderBase.RefusedMovesAsync(database.Provider("base_moves"));

    [PostgreSqlFact]
    public Task Keys_at_and_beyond_the_indexed_length_stay_distinct_and_equal_keys_share_a_row() =>
        ProviderBase.KeysOfAnyLengthAsync(database.Provider("base_keys"));

    [PostgreSqlFact]
    public Task An_image_larger_than_a_fragment_given_in_segments_reads_back_whole() =>
        ProviderBase.LargeImagesAsync(database.Provider("base_images"));

    [PostgreSqlFact]
    public Task Images_small_and_larger_than_a_read_buffer_read_back_whole_side_by_side() =>
        ProviderBase.ImagesOfMixedSizesAsync(database.Provider("base_mixed_images"));
}
