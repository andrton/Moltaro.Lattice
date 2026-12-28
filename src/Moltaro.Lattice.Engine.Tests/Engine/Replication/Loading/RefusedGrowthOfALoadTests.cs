using Moltaro.Lattice.Access;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Loading;

// A step of a load that is refused memory frees what waits for its release and is tried once more, whether it needed room
// for a root, for the growth of a structure of the engine or for a change that came during the load
// (docs/design/milestone-1-engine-contract.md, "Applying what a child receives", "Memory"). An allocation the system refuses
// is no such step: it ends the load at once (ReceivedRootRollbackTests).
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
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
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

                held.Add(TakeTheRest(opened!));
            },
        });
        opened = child;

        await ExpectAsync(refusals, master, child);
        Assert.Equal(2, growths);
        held.ForEach(array => array.Dispose());
    }

    // The change is of several frames, and the second one that comes is the first that finds no room for its bytes.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_load_whose_change_is_refused_while_a_replaced_array_waits_for_its_release_is_tried_once_more(int refusals)
    {
        const int large = 1024 * 1024;
        EngineDatabase? loading = null;
        Task<LatticeWriteResult>? change = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            // The first bytes of the load leave the master, which has taken its state for the child already.
            BeforeMasterSend = async (_, _) => await (change ??= loading!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8, data: large)).AsTask()),
        });
        loading = master;
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        var held = new List<IDisposable>();
        var last = -1;
        var repeated = 0;
        EngineDatabase? opened = null;
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit), new EngineTestInputs
        {
            BeforeChildTransactionFrame = (_, received) =>
            {
                if (received == last)
                {
                    repeated++;
                    if (refusals == 2)
                    {
                        held.Add(TakeTheRest(opened!));
                    }
                }
                else if (received == 1)
                {
                    var parts = opened!.Parts!;
                    lock (parts.Writes)
                    {
                        parts.Arena.Budget.ReserveAfterReads(1);
                        parts.Arena.Budget.ReleaseAfterReads(parts.Arena.Budget.Allocate<byte>(Replaced));
                    }

                    held.Add(TakeTheRest(opened));
                }

                last = received;
            },
        });
        opened = child;

        await ExpectAsync(refusals, master, child);
        Assert.Equal(1, repeated);
        held.ForEach(array => array.Dispose());
    }

    private static IDisposable TakeTheRest(EngineDatabase child) => child.HoldBudgetBacking(checked((int)(Limit - child.Budget.Charged - TooLittle)));

    // The load that was refused once is whole, and the one refused twice has failed.
    private static async Task ExpectAsync(int refusals, EngineDatabase master, EngineDatabase child)
    {
        var opening = child.OpenAsync().AsTask();
        if (refusals == 1)
        {
            await opening.WaitAsync(Bound);
            Assert.Equal(master.Position, child.Position);
            Pieces.ExpectSame(master, child);
            return;
        }

        var refused = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }
}
