using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// The update of a part of an entity travels to a child as the parts it changed, and not as the whole entity.
public sealed class UpdatedVersionTests
{
    [Fact]
    public async Task An_update_of_a_part_of_an_entity_gives_a_child_the_revision_and_the_version_of_its_master()
    {
        await using var master = await OpenMasterAsync(new ControlledProvider(), nonce: 0x8005_0005, VersionedTypes.Schema);
        await using var child = await OpenChildAsync(master);
        string[] entityTypes = [VersionedTypes.Numbered, VersionedTypes.Stamped];
        using var batch = master.CreateWriteBatch();
        foreach (var entityType in entityTypes)
        {
            var set = master.Set(entityType);
            await set.InsertAsync(VersionedTypes.Of(master, entityType, 1, "inserted"));
            var update = set.CreateUpdate(1L);
            update.Assign("Name", "updated");
            batch.Update(update);
        }

        var updated = await batch.CommitAsync();
        await child.WaitForPositionAsync(updated.Position);

        foreach (var entityType in entityTypes)
        {
            Assert.Equal("updated", child.Set(entityType).Get(1L)!["Name"]);
            Assert.Equal(VersionedTypes.Read(master, entityType, 1), VersionedTypes.Read(child, entityType, 1));
        }
    }
}
