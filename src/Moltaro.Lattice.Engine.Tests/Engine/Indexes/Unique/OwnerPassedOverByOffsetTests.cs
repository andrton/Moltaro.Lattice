using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Unique;

// A value of a unique index has one owner at most (docs/decisions/unique-indexes.md, "Non-null full-key equality has at most one
// matching root"), so a search by it whose Offset passes over the owner finds nothing, also while a batch gives the value to
// another entity.
public sealed class OwnerPassedOverByOffsetTests
{
    private const long Value = 7;

    // A number no entity ever has.
    private const long Absent = 1_000;

    [Theory]
    [InlineData("a key")]
    [InlineData("a set of two values")]
    public async Task Search_whose_Offset_passes_over_the_owner_of_a_value_finds_nothing_while_a_batch_gives_the_value_to_another_entity(string by)
    {
        await using var database = await EngineMaster.OpenAsync(UniqueSchema.Schema);
        var numbered = database.Set<UniqueSchema.Numbered>();
        await numbered.InsertAsync(new UniqueSchema.Numbered { Id = 1, Number = Value });
        await numbered.InsertAsync(new UniqueSchema.Numbered { Id = 2, Number = 8 });

        var key = by == "a key" ? IndexKey.Equal(Value) : IndexKey.In<long>([Value, Absent]);

        var (found, met) = await MovedValue.SearchAsync(database, MoveAsync, () => numbered.Index("ByNumber").Find(key, new LatticeFindOptions { Offset = 1 }).Items.Count);

        Assert.True(found == 0, $"The search met {met} roots and found {found} entities behind the one owner.");

        async Task MoveAsync()
        {
            using var batch = database.CreateWriteBatch();
            batch.Replace(new UniqueSchema.Numbered { Id = 1, Number = 9 });
            batch.Replace(new UniqueSchema.Numbered { Id = 2, Number = Value });
            await batch.CommitAsync();
        }
    }
}
