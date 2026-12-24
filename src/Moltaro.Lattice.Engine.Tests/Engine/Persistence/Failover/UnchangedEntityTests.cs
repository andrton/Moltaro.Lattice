using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// The revision and the versions of a state belong to the state, not to who leads or to what the store remembers of the
// leaderships: an entity nobody changed keeps them for as long as it lives.
public sealed class UnchangedEntityTests(ManyLeaderships store) : IClassFixture<ManyLeaderships>
{
    [Fact]
    public async Task An_unchanged_entity_keeps_its_revision_and_versions_on_a_master_that_reads_it_from_the_base_or_from_the_journal_alone()
    {
        await using var master = await store.OpenNextAsync();

        Assert.Equal(store.InTheBase, ManyLeaderships.Read(master, 1));
        Assert.Equal(store.InTheJournal, ManyLeaderships.Read(master, 2));
    }

    [Fact]
    public async Task An_unchanged_entity_keeps_its_revision_and_versions_on_a_child_from_its_load_and_from_the_stream()
    {
        await using var master = await store.OpenNextAsync();
        await using var child = await OpenChildAsync(master);

        Assert.Equal(store.InTheBase, ManyLeaderships.Read(child, 1));
        Assert.Equal(store.InTheJournal, ManyLeaderships.Read(child, 2));
        Assert.Equal(store.InTheJournal, store.FromTheStream);
    }
}
