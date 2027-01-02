using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// A search by the beginning of a text that is asked for its next entity after a write goes on from where it stood, and ends
// where the texts no longer begin so, as a search by a range does (docs/design/ordered-index.md, "How a range is walked").
public sealed class WritesDuringASearchTests
{
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [InlineData("s")]
    [InlineData("mmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmm")]
    public async Task Search_goes_on_after_writes_between_its_steps_and_ends_with_the_last_text_that_begins_so(string beginning)
    {
        await using var database = await WalkSchema.OpenAsync("Utf8");
        var rows = database.Set<Row>();

        foreach (var (place, ending) in new[] { "a", "c", "e", "g", "\uFFFF" }.Index())
        {
            await rows.InsertAsync(WalkRows.Of(place + 1, a: 1, b: beginning + ending));
        }

        await rows.InsertAsync(WalkRows.Of(10, a: 1, b: "zzz"));
        using var steps = rows.Index("ByAB").Find(IndexKey.Equal<int?>(1).ThenStartsWith(beginning)).GetEnumerator();

        Assert.True(steps.MoveNext());
        Assert.Equal(1, steps.Current.Id);

        // One goes, one comes between, one moves behind the search, one it returned moves ahead, and one comes after the last.
        await rows.DeleteAsync(2L);
        await rows.InsertAsync(WalkRows.Of(6, a: 1, b: beginning + "d"));
        await rows.ReplaceAsync(WalkRows.Of(4, a: 1, b: beginning));
        await rows.ReplaceAsync(WalkRows.Of(1, a: 1, b: beginning + "x"));
        await rows.InsertAsync(WalkRows.Of(7, a: 1, b: "zz"));

        var found = new List<long>();

        while (steps.MoveNext())
        {
            found.Add(steps.Current.Id);
        }

        Assert.Equal([6L, 3L, 5L], found);
    }
}
