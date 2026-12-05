using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// What the tests of the split of a leaf at the insert point share (docs/design/ordered-index.md, "Writes"):
// a leaf that a run of inserts continues, each placed right after the one before, splits where the run
// inserts when it does not fit, so that the part the run left behind stays full. The threshold of a run of
// an index is counted here from its layout, by the rule of the leaf credit the tests hold (ReservationNeed),
// and the fill of the leaves of an index from the bytes of their entries, so that neither comes from the
// member of the engine it checks.
internal static class RunSplit
{
    // The one reason of every test that needs the split at the insert point, or the bound of the reservation
    // that counts it, while the engine does not make it.
    public const string NotImplemented = "The split of a leaf at the insert point is not implemented yet.";

    // The run length at which a leaf that does not fit an insert continuing its run splits at the insert
    // point: the leaf credit of the index, and at least the entries a node holds of the widest.
    public static int ThresholdOf(IndexLayout layout) =>
        Math.Max(ReservationNeed.CreditsOf(layout).Leaf, IndexLayout.LeastEntriesPerNode);

    // The leaf fill of the index of the entity type: the bytes its leaves hold in entries and their offsets,
    // divided by its leaves times the bytes a leaf holds. 0 for an index without an entry.
    public static double FillOf(EngineDatabase database, string entityType, string index)
    {
        Assert.True(database.Schema.TryGetEntityType(entityType, out var type));
        Assert.True(type.TryGetIndex(index, out var definition));

        var layout = IndexLayout.Compile(definition, RootLayout.Compile(type, database.Schema));
        var leaves = IndexReserve.NodesOf(IndexContents.Of(database, entityType, index), layout).Where(node => node.Level == 0).ToList();

        return FillOf(layout, leaves.Count, leaves.Sum(leaf => (long)leaf.Bytes));
    }

    // The same for an index whose parts a test works itself.
    public static double FillOf(SecondaryIndex index)
    {
        var leaves = ReservationNeed.NodesOf(index).Where(node => node.Level == 0).ToList();

        return FillOf(index.Layout, leaves.Count, leaves.Sum(leaf => (long)leaf.Bytes));
    }

    private static double FillOf(IndexLayout layout, int leaves, long bytes) =>
        leaves == 0 ? 0 : (double)bytes / ((long)leaves * (layout.PayloadBytes - NodeHeader.Size));
}
