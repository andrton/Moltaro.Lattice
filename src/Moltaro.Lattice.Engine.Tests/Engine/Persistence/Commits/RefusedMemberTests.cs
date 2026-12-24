using Moltaro.Lattice.TestSupport.PartialUpdates;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits;

// A value of a unique index is found taken after every member is prepared, so the place of the member that brought it
// comes from the number of its change.
public sealed class RefusedMemberTests
{
    [Fact]
    public async Task A_batch_refused_for_a_taken_value_names_the_place_of_its_member_whatever_the_leadership_and_after_a_restart()
    {
        var store = new ControlledProvider();
        LatticeOperationId id;
        await using (var master = await OpenMasterAsync(store, nonce: 0x1_0001, UpdateSchema.Schema))
        {
            await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
            var taken = UpdateSchema.Item("eve");
            taken.Login = "ada";
            using var batch = master.CreateWriteBatch();
            batch.Insert(UpdateSchema.Item("bob"));
            batch.Insert(taken);
            batch.Insert(UpdateSchema.Item("cid"));

            var refused = await Assert.ThrowsAsync<LatticeException>(() => batch.CommitAsync().AsTask());

            Assert.Equal(LatticeErrorEnum.UniqueConstraintViolation, refused.Error);
            Assert.Equal(1, refused.OperationIndex);
            id = Assert.NotNull(refused.OperationId);
        }

        await using var next = await OpenMasterAsync(store, schema: UpdateSchema.Schema);
        Assert.Equal(1, (await next.GetOperationStatusAsync(id)).OperationIndex);
    }
}
