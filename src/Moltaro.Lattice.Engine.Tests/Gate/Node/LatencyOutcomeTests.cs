using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// An operation of a latency run that the engine fails is counted, never dropped: a write whose outcome is
// indeterminate is uncertain, since the engine may have applied it, and a refusal is refused, a read
// refused for a limit of the database included (docs/design/performance-requirements.md: uncertain
// outcomes are not reported as rejection).
public sealed class LatencyOutcomeTests
{
    [Theory]
    [InlineData(nameof(LatticeErrorEnum.IndeterminateOutcome), nameof(OperationOutcomeEnum.Uncertain))]
    [InlineData(nameof(LatticeErrorEnum.ReadLimitExceeded), nameof(OperationOutcomeEnum.Refused))]
    [InlineData(nameof(LatticeErrorEnum.WriteRejected), nameof(OperationOutcomeEnum.Refused))]
    public void A_failed_operation_is_counted_by_its_code(string code, string outcome)
    {
        Assert.Equal(Enum.Parse<OperationOutcomeEnum>(outcome), LatencyRun.OutcomeOf(Enum.Parse<LatticeErrorEnum>(code)));
    }
}
