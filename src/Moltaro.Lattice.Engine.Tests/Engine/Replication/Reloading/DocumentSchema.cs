using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The database of the reload tests with an entity type that keeps what a reload builds anew beside the values of a root: a
// version, a text of the dictionary and two collections.
internal static class DocumentSchema
{
    public static LatticeSchema Schema { get; } = ReloadSchema.With($$"""
        {
          "Id": 3, "Name": "Document", "ClrType": "{{typeof(Document).FullName}}", "Version": "Version",
          "Fields": [
            { "Id": 1, "Name": "Key", "Type": "String" },
            { "Id": 2, "Name": "Version", "Type": "String", "Nullable": true },
            { "Id": 3, "Name": "Owner", "Type": "String", "StringStorage": "Dictionary" },
            { "Id": 4, "Name": "Tags", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
            { "Id": 5, "Name": "Counts", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "Int64" } }
          ],
          "PrimaryKey": [1],
          "Indexes": [{ "Id": 1, "Name": "ByOwner", "Fields": [3] }]
        }
        """);

    // Every document of the keys, in one write, so that each has a place of its own in it.
    public static async Task InsertAsync(EngineDatabase node, params string[] keys)
    {
        var batch = node.CreateWriteBatch();
        foreach (var key in keys)
        {
            batch.Insert(new Document { Key = key, Owner = "first", Tags = ["Red", key], Counts = { ["one"] = 1 } });
        }

        await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound);
    }

    public static (Document Document, LatticeRevision Revision) Read(EngineDatabase node, string key)
    {
        Assert.True(node.Set<Document>().TryGet(key, out var document, out var revision), $"There is no document {key}.");
        return (document, revision);
    }

    // The two nodes hold the same state of the document, which its index finds in both.
    public static void ExpectSame(EngineDatabase expected, EngineDatabase actual, string key)
    {
        var ((left, itsRevision), (right, revision)) = (Read(expected, key), Read(actual, key));
        Assert.Equal((itsRevision, left.Version, left.Owner), (revision, right.Version, right.Owner));
        Assert.Equal(left.Tags.Order(), right.Tags.Order());
        Assert.Equal(left.Counts.OrderBy(count => count.Key), right.Counts.OrderBy(count => count.Key));
        Assert.Contains(actual.Set<Document>().Index("ByOwner").Find(IndexKey.Equal(left.Owner)), found => found.Key == key);
    }

    public sealed class Document
    {
        public string Key { get; set; } = "";

        public string? Version { get; set; }

        public string Owner { get; set; } = "";

        public HashSet<string> Tags { get; set; } = [];

        public Dictionary<string, long> Counts { get; set; } = [];
    }
}
