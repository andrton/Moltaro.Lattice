using System.Globalization;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// Random inserts are not taken for runs (docs/design/ordered-index.md, "Writes"): an insert continues a run
// only when it lands right after the one before in the same leaf, and the threshold asks for as many in a
// row as the leaf credit. An index on an Int64 field and one on a text field each take the identities of
// the 100,000 users of the reference fixture, or their logins, in a random order of seed 42; no insert
// splits a leaf at the insert point, so the tree is the one the split in the middle makes and its leaf fill
// no lower. The fill is reported.
public sealed class RandomInsertsTests
{
    private const int Users = 100_000;

    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData("Counted", "ByNumber")]
    [InlineData("Member", "ByLogin")]
    public void Random_inserts_never_split_a_leaf_at_the_insert_point(string entityType, string indexName)
    {
        using var tree = new SplitTree(SplitSchema.Schema, entityType, indexName);
        var identities = Enumerable.Range(1, Users).ToArray();
        var atTheInsertPoint = 0;

        new Random(42).Shuffle(identities);

        foreach (var identity in identities)
        {
            var (_, kind) = entityType == "Counted"
                ? tree.InsertNew((long)identity)
                : tree.InsertNew("user-" + identity.ToString("D8", CultureInfo.InvariantCulture), "region-01");

            atTheInsertPoint += SplitWatch.AtTheInsertPoint(kind) ? 1 : 0;
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{indexName}: {tree.Leaves().Count} leaves, leaf fill {RunSplit.FillOf(tree.Index):P1}.");

        Assert.Equal(Users, tree.Leaves().Sum(leaf => leaf.Count));
        Assert.Equal(0, atTheInsertPoint);
    }
}
