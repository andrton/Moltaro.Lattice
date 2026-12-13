using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Text;

// These observations run at phase boundaries under Writes, outside ordinary hits.
internal static class TextMetadataTestAccess
{
    public static TextCapacity Capacity(EngineDatabase node) =>
        UnderWrites(node, static parts => TextCapacity.Of(parts.Arena.Texts));

    public static TextEntry? Entry(EngineDatabase node, uint id) =>
        UnderWrites(node, parts => TextEntry.Of(parts.Arena.Texts, id));

    public static int Maintain(EngineDatabase node, int limit)
    {
        var work = UnderWrites(node, parts => parts.Arena.Texts.Maintain(limit));
        Assert.InRange(work, 0, limit);
        return work;
    }

    public static int RetireOne(EngineDatabase node)
    {
        var work = UnderWrites(node, static parts => parts.Retired.DrainStep(1));
        Assert.InRange(work, 0, 1);
        return work;
    }

    public static T UnderWrites<T>(EngineDatabase node, Func<DatabaseParts, T> measure)
    {
        var deadline = Stopwatch.StartNew();
        var wait = new SpinWait();
        T result = default!;
        Action<DatabaseParts> sample = parts => result = measure(parts);
        while (!node.TryRunMaintenanceStep(sample))
        {
            Assert.True(deadline.Elapsed < Bound, "The engine did not admit the required phase.");
            wait.SpinOnce();
        }

        return result;
    }

    public static long References(EngineDatabase node, string text, string encoding)
    {
        var expected = TextTally.EncodingOf(encoding).GetBytes(text);
        var matches = node.TextReferences().Where(entry => entry.Text.AsSpan().SequenceEqual(expected)).ToArray();
        return matches.Length == 0 ? 0 : Assert.Single(matches).References;
    }

    public static Dictionary<long, uint> TextIds(EngineDatabase node, string entity, string field, IEnumerable<long> keys)
    {
        var expected = keys.ToHashSet();
        var actual = new Dictionary<long, uint>();
        node.ForEachLiveRoot((arena, layout, _, address) =>
        {
            if (layout.EntityType.Name != entity)
            {
                return;
            }

            var reader = new RootReader(arena, layout, address);
            var key = reader.GetInteger(layout.EntityType.PrimaryKey[0]);
            if (expected.Contains(key))
            {
                var descriptor = reader.ReadDescriptor(layout.StoredFieldOf(layout.EntityType.GetField(field)));
                Assert.Equal(DescriptorKindEnum.Text, descriptor.Kind);
                actual.Add(key, checked((uint)descriptor.Location));
            }
        });

        Assert.Equal(expected.Count, actual.Count);
        return actual;
    }

    // The counter of the text table is what the budget charges for the table: the arrays the table reports to
    // the inspection of what the instance holds, here sized by the layout of the runtime and never by the
    // budget (docs/design/storage-and-maintenance.md, "The memory budget"). Both are taken under one hold of
    // the lock of the writes.
    public static void ExpectAccounting(EngineDatabase node)
    {
        var (counter, held) = UnderWrites(node, _ => (node.Counters.TextTableBytes, node.InspectHeld()));
        Assert.Equal(Bytes([.. held.Arrays.Where(array => array.Owner == "TextTable")]), counter);
    }

    public static long Bytes(IReadOnlyList<HeldArray> arrays) => arrays.Sum(HeldInventory.ArrayBytes);

    // A leaf of the locator that grew and was trimmed back to one ID keeps room for two, where a fresh leaf of
    // one ID has room for one: the trim halves a leaf only once its IDs fall to a quarter of it (TextLocator).
    // These are the bytes it keeps beyond the fresh leaf, so that a table whose page grew and is left with one
    // text holds them beyond a fresh table with that text.
    public static long KeptByALeafTrimmedToOneId => LeafBytes(2) - LeafBytes(1);

    // The two arrays of a leaf of the locator with room for this many IDs, sized by the layout of the runtime.
    public static long LeafBytes(int capacity) =>
        RuntimeLayout.ArrayBytes(typeof(long), capacity) + RuntimeLayout.ArrayBytes(typeof(int), capacity);
}
