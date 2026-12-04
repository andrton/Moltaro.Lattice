using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Report;

// The engine's footprint against one variant of the managed reference at one phase: the largest total
// the engine had in its runs and the smallest the variant had in its runs. It passes when the engine is
// at most 75% of the variant, compared in whole bytes.
internal sealed record MemoryRatio(FootprintPhaseEnum Phase, string Reference, long EngineBytes, long ReferenceBytes)
{
    public bool Passed => EngineBytes * 100 <= ReferenceBytes * MemoryGate.MostEnginePercent;
}
