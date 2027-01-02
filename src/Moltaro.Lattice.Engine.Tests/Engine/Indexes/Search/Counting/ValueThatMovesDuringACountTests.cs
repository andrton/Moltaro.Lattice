using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// A value of a unique index has one owner at most, so a count by it is never 2 (ILatticeIndex.Count: as many as Find returns),
// also while a batch gives the value to another entity: the old entry and the new one are both in the index then.
public sealed class ValueThatMovesDuringACountTests
{
    [Fact]
    public async Task Count_by_the_full_key_of_a_unique_index_is_one_while_a_batch_gives_the_value_to_another_entity()
    {
        await using var database = await ItemSchema.OpenAsync(ItemSchema.Items(3));
        var moving = Item.Of(1, 0).Code;

        var (counted, met) = await MovedValue.SearchAsync(database, MoveAsync, () => database.Set<Item>().Index("ByCode").Count(IndexKey.Equal(moving)));

        Assert.True(counted == 1, $"The count met {met} roots and counted {counted}.");

        async Task MoveAsync()
        {
            using var batch = database.CreateWriteBatch();
            batch.Replace(new Item { Id = 1, Number = ItemSchema.Counted, Code = "x", Tags = [1] });
            batch.Replace(new Item { Id = 2, Number = ItemSchema.Counted, Code = moving, Tags = [2] });
            await batch.CommitAsync();
        }
    }
}
