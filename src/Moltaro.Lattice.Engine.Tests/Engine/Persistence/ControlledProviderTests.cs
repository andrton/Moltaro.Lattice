using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The test provider keeps what the shared provider suite states of the journal, of the check of the stored catalog
// and of the line of leaderships, so that tests of the engine that rely on them rely on the same rules as a store.
public sealed class ControlledProviderTests
{
    [Fact]
    public Task A_commit_on_the_same_session_completes_while_a_journal_read_is_held_open_and_the_read_returns_its_interval_in_order_without_gaps() =>
        ProviderWrites.CommitDuringReadAsync(new ControlledProvider());

    [Fact]
    public Task The_check_of_the_stored_catalog_is_called_once_for_an_existing_store_and_its_refusal_leaves_the_store_as_it_was() =>
        ProviderConformance.CatalogCheckAsync(new ControlledProvider());

    [Fact]
    public Task Each_open_gives_the_line_of_the_leaderships_that_wrote_with_its_own_as_the_last_entry() =>
        ProviderLeaderships.LineAsync(new ControlledProvider());
}
