using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// An entity can give an index over members many entries, so entities do not bound them: a write that would give the index more
// than it can hold is refused for memory, and every entry that leaves makes room for another
// (docs/design/ordered-index.md, "An index over the members of a collection").
public sealed class MostEntriesTests
{
    [Fact]
    public async Task Write_beyond_the_most_entries_is_refused_and_entries_that_leave_make_room()
    {
        await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(CodedSchema.Schema);
        var coded = database.Set("Coded");
        var byCode = database.Parts!.Tables.Stored(1).MemberIndexes[0];

        await InsertAsync(1, [1, 2, 3]);
        await InsertAsync(2, [1, 1, 4]);
        Assert.Equal(5, byCode.Entries);

        // As if the index held so many more that two are left.
        byCode.Entries += Array.MaxLength - 7;

        await FullArena.ExpectRefusedAsync(InsertAsync(3, [5, 6, 7]));
        Assert.Equal(Array.MaxLength - 2, byCode.Entries);
        await InsertAsync(3, [5, 6]);
        await FullArena.ExpectRefusedAsync(InsertAsync(4, [8]));

        // One code of three goes with the replace, and the delete takes the other two away.
        await coded.ReplaceAsync(CodedSchema.RecordOf(database, 1, [2, 3]));
        await InsertAsync(4, [8]);
        await FullArena.ExpectRefusedAsync(InsertAsync(5, [9]));
        await coded.DeleteAsync(1L);
        await InsertAsync(5, [9, 10]);

        Assert.Equal(Array.MaxLength, byCode.Entries);
        OwnershipAudit.Expect(database);

        Task InsertAsync(long id, long[] codes) => coded.InsertAsync(CodedSchema.RecordOf(database, id, codes)).AsTask();
    }
}
