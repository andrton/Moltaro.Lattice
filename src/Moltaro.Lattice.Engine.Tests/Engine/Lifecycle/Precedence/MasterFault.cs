using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// Faults a master of PieceSchema before the test asks anything of it: a fault point of the engine
// (EngineDatabase.ArmFault, exception X3) fails the publication of an insert of the id given, which ends in
// IndeterminateOutcome. A write of a master gets its outcome only after the instance has marked its fault,
// so the master is wholly Faulted, for its reads, its writes and its waits for a position, once this
// returns.
internal static class MasterFault
{
    public static async Task FaultAsync(EngineDatabase master, long id)
    {
        master.ArmFault(EngineFaultPointEnum.BeforePublication);

        var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, name: 8)).AsTask();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
    }
}
