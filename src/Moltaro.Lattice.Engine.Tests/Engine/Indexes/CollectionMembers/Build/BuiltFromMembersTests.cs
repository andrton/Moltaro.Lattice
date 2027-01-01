using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Build;

// A master that recovers and a child that loads build an index over members from the roots they hold then
// (docs/design/ordered-index.md, "The build after a load"): an entity gives it one entry for each different key, many or none.
// What is built has full leaves and takes writes as what inserts built does.
public sealed class BuiltFromMembersTests
{
    // Three entities without a member, one entity with one, a leaf and more, and a tree of three levels. Every third entity has
    // no members at all, so that an index has fewer entries than roots as well as more.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("a master", 0, 0)]
    [InlineData("a master", 3, 0)]
    [InlineData("a master", 1, 1)]
    [InlineData("a master", 30, 7)]
    [InlineData("a master", 1_500, 7)]
    [InlineData("a child", 0, 0)]
    [InlineData("a child", 3, 0)]
    [InlineData("a child", 1, 1)]
    [InlineData("a child", 30, 7)]
    [InlineData("a child", 1_500, 7)]
    public async Task Index_is_built_from_every_member_of_every_root_and_from_roots_without_any(string node, int shelves, int members)
    {
        var access = ShelfAccess.Of("Int64");
        List<ShelfRow> stored = [.. Enumerable.Range(1, shelves).Select(id => Of(id, id % 3 == 0 ? 0 : members))];

        await using var built = await BuiltAsync(node, access, stored);

        MemberEntries.Expect(built.Database, $"{node} of {shelves} shelves", access.Indexes, stored);
        BuiltIndexes.ExpectBuilt(built.Database);

        foreach (var index in access.Indexes)
        {
            var contents = IndexContents.Of(built.Database, "Shelf", index.Name);

            Assert.Equal(contents.Entries.Count == 0, contents.Nodes == 0);
            Assert.Equal(
                stored.Where(shelf => index.EntriesOf(shelf).Any()).Select(shelf => shelf.Id),
                built.Database.Set("Shelf").Index(index.Name).Find(IndexKey.All).Select(shelf => shelf.Get<long>("Id")).Order());
        }

        if (shelves == 1_500)
        {
            Assert.Equal(3, IndexContents.Of(built.Database, "Shelf", "ByElement").Height);
        }

        // The writes of a child are its master's.
        stored.Add(Of(shelves + 1, 3));
        await access.InsertAsync(built.Writer, stored[^1]);
        stored[0] = Of(1, 2);
        await access.ReplaceAsync(built.Writer, stored[0]);
        await built.Database.WaitForPositionAsync(built.Writer.Position, Bound);

        MemberEntries.Expect(built.Database, $"{node} of {shelves} shelves after writes", access.Indexes, stored);
        OwnershipAudit.Expect(built.Database);
    }

    private static async Task<Built> BuiltAsync(string node, ShelfAccess access, IReadOnlyList<ShelfRow> shelves)
    {
        var schema = access.Compile("Utf8");

        if (node == "a child")
        {
            var master = await ReplicationNodes.OpenMasterAsync(schema);
            await InsertAsync(master);

            return new Built(await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs()), master);
        }

        var provider = new ControlledProvider();

        await using (var first = await provider.OpenJournalOnlyAsync(schema))
        {
            await InsertAsync(first);
        }

        var recovered = await provider.OpenJournalOnlyAsync(null);

        return new Built(recovered, recovered);

        async Task InsertAsync(EngineDatabase database)
        {
            foreach (var shelf in shelves)
            {
                await access.InsertAsync(database, shelf);
            }
        }
    }

    // Members no other shelf has, and some that all of them have.
    private static ShelfRow Of(long id, int members)
    {
        long[] values = [.. Enumerable.Range(0, members).Select(member => member % 2 == 0 ? member : (id * 100) + member)];

        return new ShelfRow(id)
        {
            Elements = members == 0 ? null : [.. values],
            Members = [.. values],
            Keyed = [.. values.Select(value => ((object)value, 1))],
            Values = [.. values.Select((value, place) => (place, (object?)value))],
            Lines = [.. values.Select(value => new ShelfRowLine(value, 1, HasInner: false, Inner: null))],
            Box = members == 0 ? null : [.. values.Select((value, place) => (place, new ShelfRowLine(value, 1, HasInner: false, Inner: null)))],
        };
    }

    // The database whose indexes were built, and the master that writes, which is the same one or that of a child.
    private sealed record Built(EngineDatabase Database, EngineDatabase Writer) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Database.DisposeAsync();

            if (Writer != Database)
            {
                await Writer.DisposeAsync();
            }
        }
    }
}
