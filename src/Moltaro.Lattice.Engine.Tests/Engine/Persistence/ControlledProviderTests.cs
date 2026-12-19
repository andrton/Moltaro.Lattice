using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The test provider keeps what the shared provider suite states of the journal and of the check of the stored
// catalog, so that tests of the engine that rely on either rely on the same rules as a store.
public sealed class ControlledProviderTests
{
    [Fact]
    public Task A_commit_on_the_same_session_completes_while_a_journal_read_is_held_open_and_the_read_returns_its_interval_in_order_without_gaps() =>
        ProviderWrites.CommitDuringReadAsync(new ControlledProvider());

    [Fact(Skip = NotBuiltYet.Reason)]
    public Task The_check_of_the_stored_catalog_is_called_once_for_an_existing_store_and_its_refusal_leaves_the_store_as_it_was() =>
        ProviderConformance.CatalogCheckAsync(new ControlledProvider());
}
