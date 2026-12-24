using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

// A repeat writes back the version its original wrote (LatticeEntityType.Version). It is answered from a receipt, by a
// master of another leadership than the one that numbered the state.
public sealed class RepeatedVersionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_after_a_restart_writes_back_the_versions_its_original_wrote(bool throughAChild)
    {
        var store = new ControlledProvider();
        LatticeOperationId id;
        object?[] original;
        await using (var earlier = await OpenMasterAsync(store, nonce: 0x5_0005, VersionedTypes.Schema))
        {
            (id, original) = await InsertAsync(earlier, repeatOf: null);
            Assert.Equal(original[0], VersionedTypes.Read(earlier, VersionedTypes.Numbered, 1).Version);
            Assert.Equal(original[1], VersionedTypes.Read(earlier, VersionedTypes.Stamped, 1).Version);
        }

        await using var master = await OpenMasterAsync(store, nonce: 0x6_0006, VersionedTypes.Schema);
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        await master.Set(VersionedTypes.Numbered).InsertAsync(VersionedTypes.Of(master, VersionedTypes.Numbered, 2, "later"));

        var (repeated, versions) = await InsertAsync(child ?? master, repeatOf: id);

        Assert.Equal(id, repeated);
        Assert.Equal(original, versions);
    }

    // Inserts an entity of each type in one batch and returns the versions it wrote into the records.
    private static async Task<(LatticeOperationId Id, object?[] Versions)> InsertAsync(EngineDatabase node, LatticeOperationId? repeatOf)
    {
        var numbered = VersionedTypes.Of(node, VersionedTypes.Numbered, 1, "original");
        var stamped = VersionedTypes.Of(node, VersionedTypes.Stamped, 1, "original");
        using var batch = node.CreateWriteBatch();
        batch.Insert(numbered);
        batch.Insert(stamped);
        var result = repeatOf is { } id ? await batch.CommitAsync(id) : await batch.CommitAsync();

        return (result.OperationId, [numbered["Version"], stamped["Version"]]);
    }
}
