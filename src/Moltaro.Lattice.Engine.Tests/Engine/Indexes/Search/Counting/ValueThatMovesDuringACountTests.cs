using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// A value of a unique index has one owner at most, so a count by it is never 2 (ILatticeIndex.Count: as many as Find returns),
// also while a batch gives the value to another entity: the old entry and the new one are both in the index then.
public sealed class ValueThatMovesDuringACountTests
{
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_by_the_full_key_of_a_unique_index_is_one_while_a_batch_gives_the_value_to_another_entity()
    {
        await using var database = await ItemSchema.OpenAsync(ItemSchema.Items(3));
        var moving = Item.Of(1, 0).Code;
        var met = new List<RootHandle>();
        var released = false;

        using var held = HeldPublication.Arm(database, PublicationPointEnum.AfterNewEntries);
        var written = OwnThread.Run(WriteAsync);
        await held.ReachedAsync();

        database.ArmReadSwitch(Take);

        var counted = await OwnThread.Run(() => database.Set<Item>().Index("ByCode").Count(IndexKey.Equal(moving))).WaitAsync(TestWait.Bound);

        held.Release();
        await written.WaitAsync(TestWait.Bound);

        Assert.True(counted == 1, $"The count met {met.Count} roots and counted {counted}.");

        // On the thread of the count. The batch ends when the count comes to a second root, so that the value is there too.
        void Take(RootHandle root)
        {
            met.Add(root);

            if (root != met[0] && !released)
            {
                released = true;
                held.Release();
                Assert.True(written.Wait(TestWait.Bound), $"The batch did not end within {TestWait.Bound}.");
            }

            database.ArmReadSwitch(Take);
        }

        async Task WriteAsync()
        {
            using var batch = database.CreateWriteBatch();
            batch.Replace(new Item { Id = 1, Number = ItemSchema.Counted, Code = "x", Tags = [1] });
            batch.Replace(new Item { Id = 2, Number = ItemSchema.Counted, Code = moving, Tags = [2] });
            await batch.CommitAsync();
        }
    }
}
