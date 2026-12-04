namespace Moltaro.Lattice.Measurements.Footprint;

// The bytes of a footprint attributed to one component.
internal readonly record struct FootprintComponent(FootprintComponentEnum Kind, long Bytes);
