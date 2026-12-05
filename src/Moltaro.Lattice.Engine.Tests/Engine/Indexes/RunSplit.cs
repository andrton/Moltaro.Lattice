namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// What the tests of the split of a leaf at the insert point share (docs/design/ordered-index.md, "Writes"):
// a leaf that a run of inserts continues, each placed right after the one before, splits where the run
// inserts when it does not fit, so that the part the run left behind stays full.
internal static class RunSplit
{
    // The one reason of every test that needs the split at the insert point, or the bound of the reservation
    // that counts it, while the engine does not make it.
    public const string NotImplemented = "The split of a leaf at the insert point is not implemented yet.";
}
