using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Writes;

// A collection that grows and shrinks across the forms it is stored in, packed, hashed and in chunks of 64 KiB, is found by
// what it holds after each write, by a replace and by the commands of a partial update.
public sealed class GrowingCollectionTests
{
    private static readonly int[] Counts = [1, 8, 9, 40, 257, 9_000, 20_000, 9_000, 9, 8, 1, 0, 9];

    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("ByElement")]
    [InlineData("ByMember")]
    [InlineData("ByKeyed")]
    public async Task Entity_is_found_by_exactly_the_members_of_a_collection_that_grows_and_shrinks(string index)
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();
        await shelves.InsertAsync(new Shelf<long, long?> { Id = 1 });
        await shelves.InsertAsync(Of(2, 1));

        foreach (var count in Counts)
        {
            await shelves.ReplaceAsync(Of(1, count));

            ExpectFoundBy(count);
        }

        // One more and one less, by commands, at the border of the packed form.
        foreach (var number in new long[] { 9, 10 })
        {
            var update = shelves.CreateUpdate(1L);
            update.ListAppend("Elements", (long?)number);
            update.SetAdd("Members", (long?)number);
            update.MapSet("Keyed", number, 0);
            await update.CommitAsync();

            ExpectFoundBy((int)number + 1);
        }

        foreach (var number in new long[] { 10, 9, 8 })
        {
            var update = shelves.CreateUpdate(1L);
            update.ListRemove("Elements", (int)number);
            update.SetRemove("Members", (long?)number);
            update.MapRemove("Keyed", number);
            await update.CommitAsync();

            ExpectFoundBy((int)number);
        }

        void ExpectFoundBy(int count)
        {
            var byMember = shelves.Index(index);

            foreach (var member in new long[] { 0, 1, 7, 8, 9, count - 1 }.Where(member => member >= 0 && member < count))
            {
                Assert.Contains(1L, byMember.Find(IndexKey.Equal(member)).Select(shelf => shelf.Id));
            }

            Assert.DoesNotContain(1L, byMember.Find(IndexKey.All.Range(IndexBound.Inclusive((long)count), null)).Select(shelf => shelf.Id));
            Assert.Equal(count == 0 ? [2L] : [1L, 2L], byMember.Find(IndexKey.All).Select(shelf => shelf.Id).Order());
        }
    }

    private static Shelf<long, long?> Of(long id, int count)
    {
        long[] numbers = [.. Enumerable.Range(0, count).Select(number => (long)number)];

        return new Shelf<long, long?> { Id = id, Elements = [.. numbers], Members = [.. numbers], Keyed = numbers.ToDictionary(number => number, _ => 0) };
    }
}
