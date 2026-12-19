using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The test provider keeps what the shared provider suite states of the journal, so that tests of the engine
// that read the journal while it commits rely on the same rules as a store.
public sealed class ControlledProviderTests
{
    [Fact]
    public Task A_commit_on_the_same_session_completes_while_a_journal_read_is_held_open_and_the_read_returns_its_interval_in_order_without_gaps() =>
        ProviderWrites.CommitDuringReadAsync(new ControlledProvider());
}
