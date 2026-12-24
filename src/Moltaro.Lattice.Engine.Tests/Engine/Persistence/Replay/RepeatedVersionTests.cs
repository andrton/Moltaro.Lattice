using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

// A repeat writes back the version its original wrote (LatticeEntityType.Version). It is answered from a receipt, by a
// master of another leadership than the one that numbered the state.
public sealed class RepeatedVersionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_repeat_after_a_restart_writes_back_the_versions_its_original_wrote(bool inABatch, bool throughAChild)
    {
        var store = new ControlledProvider();
        LatticeOperationId[] ids;
        object?[] original;
        await using (var earlier = await OpenMasterAsync(store, nonce: 0x8005_0005, VersionedTypes.Schema))
        {
            (ids, original) = await InsertAsync(earlier, inABatch, repeatOf: null);
            Assert.Equal(original[0], VersionedTypes.Read(earlier, VersionedTypes.Numbered, 1).Version);
            Assert.Equal(original[1], VersionedTypes.Read(earlier, VersionedTypes.Stamped, 1).Version);
        }

        await using var master = await OpenMasterAsync(store, nonce: 0x6_0006, VersionedTypes.Schema);
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        await master.Set(VersionedTypes.Numbered).InsertAsync(VersionedTypes.Of(master, VersionedTypes.Numbered, 2, "later"));

        var (repeated, versions) = await InsertAsync(child ?? master, inABatch, repeatOf: ids);

        Assert.Equal(ids, repeated);
        Assert.Equal(original, versions);
    }

    // Inserts an entity of each type, in one batch or each by a write of its own, or repeats those writes. Returns them and
    // the versions they wrote into the records.
    private static async Task<(LatticeOperationId[] Ids, object?[] Versions)> InsertAsync(EngineDatabase node, bool inABatch, LatticeOperationId[]? repeatOf)
    {
        LatticeRecord[] records =
        [
            VersionedTypes.Of(node, VersionedTypes.Numbered, 1, "original"),
            VersionedTypes.Of(node, VersionedTypes.Stamped, 1, "original"),
        ];
        var ids = new List<LatticeOperationId>();
        if (inABatch)
        {
            using var batch = node.CreateWriteBatch();
            foreach (var record in records)
            {
                batch.Insert(record);
            }

            ids.Add((repeatOf is null ? await batch.CommitAsync() : await batch.CommitAsync(repeatOf[0])).OperationId);
        }
        else
        {
            foreach (var record in records)
            {
                var set = node.Set(record.EntityType.Name);
                ids.Add((repeatOf is null ? await set.InsertAsync(record) : await set.InsertAsync(record, repeatOf[ids.Count])).OperationId);
            }
        }

        return ([.. ids], [.. records.Select(record => record["Version"])]);
    }
}
