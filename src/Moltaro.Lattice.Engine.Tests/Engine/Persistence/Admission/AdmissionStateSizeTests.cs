using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

// Every commit writes the whole admission state into the control row (ILatticePersistenceSession.CommitAsync), so
// its bytes do not grow with the number of generations one retention keeps: consecutive generations of one
// retention are kept as one range (docs/design/operation-retry-protocol.md).
public sealed class AdmissionStateSizeTests
{
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task The_admission_state_a_commit_writes_does_not_grow_with_the_generations_of_one_retention()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, retention: TimeSpan.FromHours(1));
        var pieces = master.Set<PieceSchema.Piece>();
        var lengths = new List<int>();

        // A write in each of 50 generations, all within the retention of the first.
        for (var generation = 1; generation <= 50; generation++)
        {
            await pieces.UpsertAsync(PieceSchema.Of(1, 4));
            lengths.Add(provider.Head.AdmissionState.Length);
            time.Advance(WriteCoordinator.GenerationDuration);
        }

        Assert.All(lengths.Skip(2), length => Assert.Equal(lengths[2], length));
    }
}
