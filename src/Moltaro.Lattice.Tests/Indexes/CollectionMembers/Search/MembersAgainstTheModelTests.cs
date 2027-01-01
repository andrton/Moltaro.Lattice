using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// Random searches of indexes over members, over every type a member can have and every form of a collection, give what the
// model of an index gives over the same entities (IndexModel), by name and through a class, in both directions and page by
// page, first as the inserts left the indexes and then after changes.
// LATTICE_MEMBER_SEEDS gives the seeds of each type in a long run and LATTICE_MEMBER_FIRST_SEED the first of them; a failure
// names its seed.
public sealed class MembersAgainstTheModelTests(ITestOutputHelper output)
{
    private const int Shelves = 60;

    private const int Searches = 40;

    private static readonly int Seeds = LongRun.Number("LATTICE_MEMBER_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_MEMBER_FIRST_SEED", 1);

    public static TheoryData<string> MemberTypes => [.. ShelfSchema.MemberTypes.Select(member => member.Name)];

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(MemberTypes))]
    public async Task Searches_by_a_value_a_set_and_a_range_with_up_to_three_conditions_find_what_the_model_does(string type)
    {
        var kept = 0;
        var told = 0;

        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            // Every other type is in the other encoding.
            var data = new ShelfData(ShelfAccess.Of(type), (2 * seed) + (type.Length % 2), Shelves);
            await using var database = await TestDatabases.OpenMasterAsync(data.Schema);

            await ShelfWrites.InsertAsync(database, data);

            for (var search = 0; search < Searches; search++)
            {
                if (search == Searches / 2)
                {
                    await ShelfWrites.ChangeAsync(database, data, changes: Shelves);
                }

                kept += ShelfAnswer.Expect(database, data.On("master"), data.Access, data.Shelves, data.NextSearch(), data.Random).Kept > 0 ? 1 : 0;

                var (searched, conditions) = data.NextWithConditions();
                var result = ShelfAnswer.Expect(database, data.On("master"), data.Access, data.Shelves, searched, data.Random, conditions);
                told += result is { Kept: > 0, Rejected: > 0 } ? 1 : 0;
            }
        }

        output.WriteLine($"{kept} of {Seeds * Searches} searches found something; the conditions of {told} kept some and rejected others.");
        Assert.True(kept >= Seeds * Searches / 2, $"Only {kept} of {Seeds * Searches} searches found something.");
        Assert.True(told >= Seeds * Searches / 10, $"The conditions of only {told} of {Seeds * Searches} searches kept some and rejected others.");
    }
}
