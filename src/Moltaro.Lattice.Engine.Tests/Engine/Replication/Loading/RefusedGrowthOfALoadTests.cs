using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Loading;

// A step of a load that is refused memory frees what waits for its release and is tried once more, whether it needed room
// for a root or for the growth of a structure of the engine (docs/design/milestone-1-engine-contract.md, "Applying what a
// child receives", "Memory"). An allocation the system refuses is no such step: it ends the load at once
// (ReceivedRootRollbackTests).
public sealed class RefusedGrowthOfALoadTests
{
    private const long Limit = 32L * 1024 * 1024;

    // More than the segment the first root of a load takes, so that the load fits once this is free.
    private const int Replaced = 6 * 1024 * 1024;

    // Less than the list of prepared changes takes when it grows.
    private const int TooLittle = 64;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_load_whose_growth_is_refused_while_a_replaced_array_waits_for_its_release_is_tried_once_more(int refusals)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        var growths = 0;
        var held = new List<IDisposable>();
        EngineDatabase? opened = null;
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit), new EngineTestInputs
        {
            BeforeReceivedRootListGrowth = (_, _, arena, _) =>
            {
                if (++growths > refusals)
                {
                    return;
                }

                if (growths == 1)
                {
                    arena.Budget.ReserveAfterReads(1);
                    arena.Budget.ReleaseAfterReads(arena.Budget.Allocate<byte>(Replaced));
                }

                held.Add(opened!.HoldBudgetBacking(checked((int)(Limit - opened.Budget.Charged - TooLittle))));
            },
        });
        opened = child;
        var opening = child.OpenAsync().AsTask();

        if (refusals == 1)
        {
            await opening.WaitAsync(Bound);
            Assert.Equal(written.Position, child.Position);
            Pieces.ExpectSame(master, child);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        }

        Assert.Equal(2, growths);
        held.ForEach(array => array.Dispose());
    }
}
