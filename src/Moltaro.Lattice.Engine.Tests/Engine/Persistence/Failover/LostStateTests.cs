using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// Writes on a state read before a failover (docs/decisions/session-consistency.md): the next master makes another state of
// the same entity by the write of the same number, and a write that expects the lost state conflicts with it.
public sealed class LostStateTests
{
    // The random halves of the two leaderships differ above their low 16 bits only, which an Int64 version carries apart
    // from the others, one of them in the highest bit too.
    private const uint EarlierNonce = 0x8005_0000;
    private const uint NextNonce = 0x6_0000;

    public static IEnumerable<TheoryDataRow<string, string, bool, bool>> Writes
    {
        get
        {
            foreach (var inABatch in new[] { false, true })
            {
                yield return new("Int64", "replace", inABatch, false);
                yield return new("Int64", "delete", inABatch, false);
                yield return new("String", "replace", inABatch, false);
                yield return new("String", "delete", inABatch, false);
                yield return new("String", "update", inABatch, false);
                yield return new("Revision", "update", inABatch, false);
            }

            yield return new("Int64", "replace", false, true);
            yield return new("String", "delete", false, true);
            yield return new("Revision", "update", false, true);
        }
    }

    [Theory(Skip = NotBuiltYet.Revision)]
    [MemberData(nameof(Writes))]
    public async Task A_write_that_expects_the_state_of_a_lost_commit_conflicts(string token, string kind, bool inABatch, bool throughAChild)
    {
        var write = new ExpectingWrite(token, kind, inABatch);
        var store = new ControlledProvider();
        await using var earlier = await OpenMasterAsync(store, EarlierNonce, VersionedTypes.Schema);
        await write.InsertAsync(earlier, 1, "kept");
        var standby = store.Copy();
        var lost = await write.InsertAsync(earlier, 2, "lost");
        var expected = write.Read(earlier, 2);

        await using var master = await OpenMasterAsync(standby, NextNonce, VersionedTypes.Schema);
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        var written = await write.InsertAsync(master, 2, "written");
        Assert.Equal(PositionSequence.Of(lost.Position), PositionSequence.Of(written.Position));
        var node = child ?? master;
        await node.WaitForPositionAsync(written.Position);

        var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WriteAsync(node, expected, "changed"));

        Assert.Equal(LatticeErrorEnum.RevisionConflict, refused.Error);
        Assert.Equal("written", master.Set(write.EntityType).Get(2L)!["Name"]);
    }

    [Theory]
    [InlineData("Int64", "replace")]
    [InlineData("String", "delete")]
    [InlineData("Revision", "update")]
    public async Task A_write_that_expects_a_state_the_standby_received_succeeds_on_the_next_master(string token, string kind)
    {
        var write = new ExpectingWrite(token, kind, inABatch: true);
        var store = new ControlledProvider();
        await using var earlier = await OpenMasterAsync(store, EarlierNonce, VersionedTypes.Schema);
        await write.InsertAsync(earlier, 1, "kept");
        var expected = write.Read(earlier, 1);

        await using var master = await OpenMasterAsync(store.Copy(), NextNonce, VersionedTypes.Schema);

        Assert.True((await write.WriteAsync(master, expected, "changed")).Changed);
    }
}
