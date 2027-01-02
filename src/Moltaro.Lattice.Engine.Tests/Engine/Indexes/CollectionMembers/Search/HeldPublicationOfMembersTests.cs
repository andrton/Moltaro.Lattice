using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// A batch deletes the shelf with a member and gives that member to another shelf, and its publication is held between two of
// its steps (docs/design/write-path.md, "How a publication is made"). A search by a member finds the state before the batch
// until the position is published, and the state after it from then on.
public sealed class HeldPublicationOfMembersTests
{
    // The ids of the shelves found by the member 1, which the batch moves, and by 2, which it takes away.
    [Theory]
    [InlineData(nameof(PublicationPointEnum.AfterNewEntries), new[] { 1L }, new[] { 2L })]
    [InlineData(nameof(PublicationPointEnum.AfterPosition), new[] { 2L }, new long[0])]
    public async Task Search_by_a_member_finds_its_holder_while_a_batch_gives_the_member_to_another(string point, long[] byTheMoved, long[] byTheRemoved)
    {
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();
        await shelves.InsertAsync(new Shelf<long, long?> { Id = 1, Members = [1] });
        await shelves.InsertAsync(new Shelf<long, long?> { Id = 2, Members = [2] });

        using var held = HeldPublication.Arm(database, Enum.Parse<PublicationPointEnum>(point));
        var commit = OwnThread.Run(() =>
        {
            using var batch = database.CreateWriteBatch();
            batch.Delete<Shelf<long, long?>, long>(1L);
            batch.Replace(new Shelf<long, long?> { Id = 2, Members = [1] });
            OwnThread.Wait(batch.CommitAsync());
        });

        await held.ReachedAsync();
        ExpectFound(byTheMoved, byTheRemoved, $"at {point}");

        held.Release();
        await commit.WaitAsync(TestWait.Bound);
        ExpectFound([2], [], "after the batch");

        void ExpectFound(long[] one, long[] two, string when)
        {
            var found = (FoundBy(1), FoundBy(2));

            Assert.True(one.SequenceEqual(found.Item1) && two.SequenceEqual(found.Item2),
                $"The members 1 and 2 found [{string.Join(", ", found.Item1)}] and [{string.Join(", ", found.Item2)}] {when}, not [{string.Join(", ", one)}] and [{string.Join(", ", two)}].");
        }

        List<long> FoundBy(long member) => [.. shelves.Index("ByMember").Find(IndexKey.Equal(member), new LatticeFindOptions()).Items.Select(shelf => shelf.Id)];
    }
}
