using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// The digest of every side at one point of the gate, and its answers to the reads of SideStates, in their
// order.
internal sealed record SidePoint(IReadOnlyList<string> Digests, IReadOnlyList<IReadOnlyList<ReadAnswer>> Answers);
