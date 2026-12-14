using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;

// What the tests of the build state of the secondary indexes of a database (docs/design/ordered-index.md,
// "The build after a load", "The reservation"): that they hold the entries of another database that holds the
// same entities; that their trees have the shape of a B+tree (TreeShape) and no unique index holds a value
// twice; and what a build leaves beside that: every leaf but the last full, no record of a run in any leaf,
// and a pool that holds no node, as an index no preparation touched. The trees are read under the lock of
// the writes (EngineDatabase.WithOwnershipAudit).
internal static class BuiltIndexes
{
    // Every index of the actual database holds the entries of the expected one: the same keys in the order of
    // the index, each with the entity it has on the expected one, and a search of every key (IndexKey.All)
    // finds those entities in that order. Among the entities of one key the order follows the identities of
    // their roots, which each node gives its own, so they are compared as a set.
    public static void ExpectSame(EngineDatabase expected, EngineDatabase actual)
    {
        foreach (var entityType in expected.Schema.EntityTypes)
        {
            foreach (var index in entityType.Indexes)
            {
                var entries = IndexContents.Of(expected, entityType.Name, index.Name).Entries;
                var keys = entries.Select(entry => BuildSchema.TextOf(entry.Key)).ToList();
                var held = IndexContents.Of(actual, entityType.Name, index.Name).Entries;
                var found = actual.Set(entityType.Name).Index(index.Name).Find(IndexKey.All).ToList();

                Assert.Equal(keys, held.Select(entry => BuildSchema.TextOf(entry.Key)));
                Assert.Equal(Paired(entries), Paired(held));
                Assert.Equal(keys, found.Select(record => BuildSchema.TextOf(index.Parts.Select(part => record[part.Field.Name]))));
                Assert.Equal(entries.Select(entry => entry.Entity).Order(), found.Select(record => record.Get<long>("Id")).Order());
            }
        }
    }

    // Every index of the database has the shape of a B+tree, and no unique index holds a value twice.
    public static void ExpectShape(EngineDatabase database) => database.WithOwnershipAudit(() =>
    {
        foreach (var index in IndexesOf(database))
        {
            TreeShape.EntriesOf(index);

            Assert.False(index.IsUnique && index.HoldsAValueTwice(), $"The unique index {index.Definition.Name} holds a value twice.");
        }
    });

    // Every index of the database is as a build leaves it: in the shape of a B+tree; every leaf but the last
    // holds every entry that fits it, so the first entry of the next leaf does not; no leaf records a run; and
    // its pool holds no node, since the standing reserve is taken by the first preparation that touches the
    // index, not at the open (docs/design/ordered-index.md, "The reservation").
    public static void ExpectBuilt(EngineDatabase database)
    {
        ExpectShape(database);

        database.WithOwnershipAudit(() =>
        {
            foreach (var index in IndexesOf(database))
            {
                var name = index.Definition.Name;
                var nodes = index.Tree.Nodes();
                var leaves = nodes.Where(node => node.Level == 0).ToList();
                var offset = index.Layout.HasText ? IndexLayout.OffsetBytes : 0;
                var capacity = index.Layout.PayloadBytes - NodeHeader.Size;

                for (var leaf = 0; leaf + 1 < leaves.Count; leaf++)
                {
                    var bytes = leaves[leaf].Items.Sum(entry => entry.Length + offset);
                    var next = leaves[leaf + 1].Items[0].Length + offset;

                    Assert.True(bytes + next > capacity, $"The leaf {leaf} of {name} holds {bytes} of {capacity} bytes, and the next entry of {next} bytes fits it.");
                }

                Assert.All(nodes, node => Assert.Equal(0, node.RunLength));
                Assert.Equal(0, index.Tree.ReservedNodes);
            }
        });
    }

    // Each entry as its key and its entity, in an order of their own.
    private static IEnumerable<string> Paired(List<(object?[] Key, long Entity)> entries) =>
        entries.Select(entry => $"{BuildSchema.TextOf(entry.Key)}\u0002{entry.Entity}").Order(StringComparer.Ordinal);

    private static List<SecondaryIndex> IndexesOf(EngineDatabase database) =>
        [.. database.Parts!.Tables.InSchemaOrder.SelectMany(table => table.Indexes.ToArray())];
}
