using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes.RandomAbsences;

// A store that confirms, does not confirm, vanishes for less than a window and comes back at moments a seed chooses, under
// writers on the master and on two children. What every caller was told is then held against the store, the nodes and a
// master opened after the run (docs/design/milestone-1-engine-contract.md, "A store that answers and does not confirm").
public sealed class RandomAbsenceProbes
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task What_every_caller_was_told_agrees_with_the_store_with_the_nodes_and_with_a_reopened_master(int seed)
    {
        await using var run = await AbsenceRun.OpenAsync(seed);
        await run.RunAsync(steps: 600);
        await run.ExpectAgreementAsync().WaitAsync(Bound);
    }
}
