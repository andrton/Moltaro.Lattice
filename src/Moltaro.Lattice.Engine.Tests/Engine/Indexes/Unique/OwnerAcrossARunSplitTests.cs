using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Unique;

// The owner of a value of a unique index is found across the fence of a split at the insert point by the
// descent that finds it across any fence (docs/design/ordered-index.md, "The search by a full key";
// OwnerAtLeafBoundaryTests): a run that fills a leaf that is not the last and splits it at its end leaves
// the entry before the fence as the last of the full leaf and the entry after it alone in the new leaf,
// equal to the separator that names it. Numbered of UniqueSchema, 123 entities in ascending order, Number a
// thousand times the Id minus one, whose entries fill two leaves of 61 and start a third; the last 30 of
// the first leaf go, and a run of 31 numbers after the 31 left fills it and splits it at its end. Each of
// the two values beside the fence is taken by its entity alone: an insert of another entity with it and a
// replace of entity 1 onto it are refused, and a search finds that one owner.
public sealed class OwnerAcrossARunSplitTests
{
    private const int Built = 123;

    private const long Spacing = 1_000;

    private const long RunStart = 1_000;

    [Fact(Skip = RunSplit.NotImplemented)]
    public async Task The_values_on_either_side_of_the_fence_of_a_split_at_the_insert_point_are_taken_by_their_owners_alone()
    {
        await using var database = await EngineMaster.OpenAsync(UniqueSchema.Schema);
        var numbered = database.Set<UniqueSchema.Numbered>();

        for (var id = 1L; id <= Built; id++)
        {
            await numbered.InsertAsync(new UniqueSchema.Numbered { Id = id, Number = (id - 1) * Spacing });
        }

        for (var id = 32L; id <= 61; id++)
        {
            await numbered.DeleteAsync(id);
        }

        var head = 30 * Spacing;

        for (var step = 1; step <= 31; step++)
        {
            await numbered.InsertAsync(new UniqueSchema.Numbered { Id = RunStart + step, Number = head + step });
        }

        // The premise: the run filled the first leaf and split it at its end.
        var leaves = IndexTree<long>.Of(database, "Numbered", "ByNumber").Leaves;

        Assert.Equal((61, head + 30), (leaves[0].Count, leaves[0][^1]));
        Assert.Equal([head + 31], leaves[1]);

        var next = 100_000L;

        foreach (var step in new[] { 30, 31 })
        {
            var value = head + step;

            await UniqueSchema.ExpectTakenAsync("ByNumber", numbered.InsertAsync(new UniqueSchema.Numbered { Id = next, Number = value }).AsTask());
            await UniqueSchema.ExpectTakenAsync("ByNumber", numbered.ReplaceAsync(new UniqueSchema.Numbered { Id = 1, Number = value }).AsTask());

            Assert.Null(numbered.Get(next++));
            Assert.Equal([RunStart + step], numbered.Index("ByNumber").Find(IndexKey.Equal(value)).Select(found => found.Id));
        }
    }
}
