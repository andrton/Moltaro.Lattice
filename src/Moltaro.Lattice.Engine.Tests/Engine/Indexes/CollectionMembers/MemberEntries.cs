using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers;

// Holds the entries of the indexes of Shelf, as the engine shows them (IndexContents), against the model: one for each
// different key of each shelf and no other, in the order of the index.
internal static class MemberEntries
{
    public static void Expect(EngineDatabase database, string node, ShelfData data) =>
        Expect(database, data.On(node), data.Access.Indexes, data.Shelves);

    public static void Expect(EngineDatabase database, string where, IEnumerable<ShelfIndex> indexes, IReadOnlyCollection<ShelfRow> shelves)
    {
        foreach (var index in indexes)
        {
            var model = index.Index.Model;
            var entries = IndexContents.Of(database, "Shelf", index.Name).Entries.Select(entry => new ModelEntry(entry.Entity, entry.Key)).ToList();
            var expected = shelves.SelectMany(index.EntriesOf).ToList();

            for (var place = 1; place < entries.Count; place++)
            {
                IndexModel.Check(
                    model.CompareKeys(entries[place - 1].Key, entries[place].Key) <= 0,
                    () => $"{where}: {entries[place]} comes after {entries[place - 1]} in {index}.");
            }

            // Entries of one key lie in the order of their roots, which the model does not know.
            expected.Sort(ByKeyAndId);
            entries.Sort(ByKeyAndId);

            for (var place = 0; place < Math.Min(expected.Count, entries.Count); place++)
            {
                IndexModel.Check(
                    ByKeyAndId(expected[place], entries[place]) == 0,
                    () => $"{where}: {index} has {entries[place]} at {place}, where the model has {expected[place]}.");
            }

            IndexModel.Check(expected.Count == entries.Count, () => $"{where}: {index} has {entries.Count} entries, and the model has {expected.Count}.");

            int ByKeyAndId(ModelEntry left, ModelEntry right) =>
                model.CompareKeys(left.Key, right.Key) is var order && order != 0 ? order : left.Id.CompareTo(right.Id);
        }
    }
}
