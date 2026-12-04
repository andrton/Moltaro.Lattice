using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Text;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Text;

// The arrays the text table holds, by structure, as each structure reports them to the inspection of what an
// instance holds: the branches of the pages of the locator and its leaves, the writer entries with their
// branches, the active bucket set and the old one, which is empty unless a migration is under way. The
// budget charges the table by these arrays and nothing else (docs/design/storage-and-maintenance.md,
// "The memory budget").
internal sealed record TextCapacity(
    IReadOnlyList<HeldArray> LocatorDirectory,
    IReadOnlyList<HeldArray> LocatorLeaves,
    IReadOnlyList<HeldArray> WriterMetadata,
    IReadOnlyList<HeldArray> ActiveBuckets,
    IReadOnlyList<HeldArray> OldBuckets,
    bool Migrating)
{
    // Under the lock of the writes. The structures together report exactly what the table reports.
    public static TextCapacity Of(TextTable texts)
    {
        var locator = new List<HeldArray>();
        texts.Locator.ReportHeld(locator);
        var writer = new List<HeldArray>();
        texts.WriterSlots.ReportHeld(writer);
        var active = new List<HeldArray>();
        texts.ActiveBuckets.ReportHeld(active);
        var old = new List<HeldArray>();
        texts.OldBuckets?.ReportHeld(old);

        var table = new List<HeldArray>();
        texts.ReportHeld(table);
        List<HeldArray> parts = [.. locator, .. writer, .. active, .. old];
        Assert.Equal(table.Count, parts.Count);
        Assert.Empty(Added(table, parts));

        // A branch of the pages is an array of references; a leaf is an array of addresses and one of ordinals.
        var directory = locator.Where(array => array.ElementType == typeof(object)).ToArray();
        var leaves = locator.Where(array => array.ElementType != typeof(object)).ToArray();
        return new TextCapacity(directory, leaves, writer, active, old, texts.OldBuckets is not null);
    }
}
