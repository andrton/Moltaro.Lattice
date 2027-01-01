using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// An entity of which every member matches is met once for each of them. A search asks first whether it has returned it
// (docs/decisions/index-access.md, "Cost of a search"): to look through the members at every meeting takes the square of
// their number, which for the searches here is over 10^10 members, minutes, in place of a few million entries.
public sealed class EveryMemberMatchesTests
{
    private const int Members = 50_000;

    private const int Searches = 20;

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Entity_of_very_many_matching_members_is_passed_over_at_each_of_them_without_a_look_at_its_members()
    {
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();
        await shelves.InsertAsync(new Shelf<long, long?> { Id = 1, Elements = [.. Enumerable.Range(0, Members).Select(member => (long?)member)] });

        using var late = new CancellationTokenSource(TestWait.Bound);
        var searched = 0;

        // Each search of a wrong engine ends within seconds, so the loop ends soon after the bound.
        await OwnThread.Run(() =>
        {
            for (; searched < Searches && !late.IsCancellationRequested; searched++)
            {
                var byElement = shelves.Index("ByElement");
                var page = byElement.Find(IndexKey.All, new LatticeFindOptions { Limit = 1, Reverse = searched % 2 == 0 });

                Assert.Equal((1, false), (page.Items.Count, page.HasMore));
                Assert.Empty(byElement.Find(IndexKey.All, new LatticeFindOptions { Offset = 1, Limit = 1 }).Items);
            }
        });

        Assert.True(searched == Searches, $"Only {searched} of {Searches} searches over {Members} members of one entity ended within {TestWait.Bound}.");
    }
}
