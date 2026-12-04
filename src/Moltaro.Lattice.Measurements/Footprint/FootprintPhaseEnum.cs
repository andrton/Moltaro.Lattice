namespace Moltaro.Lattice.Measurements.Footprint;

// The two points at which the memory gate compares the sides, at identical logical states.
internal enum FootprintPhaseEnum
{
    // After the fixture is loaded and the side has settled.
    AfterLoad,

    // After the churn trace, which ends at the fixture's state, and the side has settled again.
    AfterChurn,
}
