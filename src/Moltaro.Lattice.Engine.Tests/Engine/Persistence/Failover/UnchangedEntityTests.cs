using Moltaro.Lattice.TestSupport;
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

    // The one exception. A repeat makes the version from its receipt, which keeps the number of the write and not its
    // leadership, and the line no longer says whose the number was. So the write on that version conflicts though nobody
    // changed the entity; one on the entity as it is read does not.
    [Theory(Skip = NotBuiltYet.Revision)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_whose_leadership_was_cut_from_the_line_writes_back_versions_on_which_the_next_write_conflicts(bool throughAChild)
    {
        await using var master = await store.OpenNextAsync();
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        var node = child ?? master;
        var entities = ManyLeaderships.Entities(node, 1);

        var repeated = await ManyLeaderships.InsertAsync(node, entities, repeatOf: store.FirstInsert);

        Assert.Equal(store.FirstInsert, repeated.OperationId);
        foreach (var entity in entities)
        {
            var set = node.Set(entity.EntityType.Name);
            var refused = await Assert.ThrowsAsync<LatticeException>(() => set.ReplaceAsync(entity).AsTask());
            Assert.Equal(LatticeErrorEnum.RevisionConflict, refused.Error);
            await set.ReplaceAsync(set.Get(1L)!);
        }
    }
}
