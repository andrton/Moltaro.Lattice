using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries;

// After any writes, one by one, as partial updates and in batches, an index over members holds exactly one entry for each
// different key of each entity, a fresh build of the same entities holds the same, and every block of the arena has its owner
// (docs/design/ordered-index.md). Over every type a member can have and every form of a collection.
// LATTICE_MEMBER_SEEDS gives the seeds of each type in a long run and LATTICE_MEMBER_FIRST_SEED the first of them.
public sealed class EntriesAfterWritesTests
{
    private const int Shelves = 40;

    private const int Rounds = 5;

    private const int Changes = 24;

    private static readonly int Seeds = LongRun.Number("LATTICE_MEMBER_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_MEMBER_FIRST_SEED", 1);

    public static TheoryData<string> MemberTypes => [.. ShelfSchema.MemberTypes.Select(member => member.Name)];

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(MemberTypes))]
    public async Task Index_holds_one_entry_for_each_different_key_of_each_entity_after_any_writes_and_a_fresh_build_holds_the_same(string type)
    {
        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            // Every other type is in the other encoding.
            var data = new ShelfData(ShelfAccess.Of(type), (2 * seed) + (type.Length % 2), Shelves);
            var provider = new ControlledProvider();

            await using (var master = await provider.OpenJournalOnlyAsync(data.Schema))
            {
                await ShelfWrites.InsertAsync(master, data);
                MemberEntries.Expect(master, "master after the inserts", data);

                for (var round = 1; round <= Rounds; round++)
                {
                    await ShelfWrites.ChangeAsync(master, data, Changes);
                    MemberEntries.Expect(master, $"master after the round {round} of changes", data);
                }

                OwnershipAudit.Expect(master);
            }

            await using var reopened = await provider.OpenJournalOnlyAsync(null);
            MemberEntries.Expect(reopened, "master that built its indexes anew", data);

            await ShelfWrites.ChangeAsync(reopened, data, Changes);
            MemberEntries.Expect(reopened, "master that built its indexes anew, after changes", data);
            OwnershipAudit.Expect(reopened);
        }
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Index_holds_no_entry_once_every_entity_is_deleted()
    {
        var data = new ShelfData(ShelfAccess.Of("Folded"), FirstSeed, Shelves);
        await using var database = await EngineMaster.OpenAsync(data.Schema);
        await ShelfWrites.InsertAsync(database, data);

        while (data.Shelves.Count > 0)
        {
            await database.Set("Shelf").DeleteAsync(data.Remove().Id);
        }

        foreach (var index in data.Access.Indexes)
        {
            Assert.Equal(0, IndexContents.Of(database, "Shelf", index.Name).Nodes);
        }

        OwnershipAudit.Expect(database);
    }
}
