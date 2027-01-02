using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// An entity that a count has counted and that a write then puts ahead of it, moved or deleted and created again, counts once
// (ILatticeIndex.Count: each once): a new entity of the same key is another root, which the count meets as any other. The write
// comes at a root of the first round, and the count meets what it wrote in the second.
public sealed class MetAgainDuringACountTests
{
    private const int Items = EntityTable.EntriesPerRound + 40;

    // A set of values of the unique index, which goes on after the one entity of each.
    private const string EveryCode = "a set of every code";

    // The full key meets an item again only as another root.
    public static TheoryData<string, bool> Cases => new()
    {
        { "the full key", true },
        { "leading fields", false },
        { "leading fields", true },
        { "a beginning", false },
        { "a beginning", true },
        { "a set", false },
        { "a set", true },
        { "every tag", false },
        { "every tag", true },
        { "a range of tags", false },
        { "a range of tags", true },
        { EveryCode, false },
    };

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Cases))]
    public async Task Entity_that_a_write_puts_ahead_of_a_count_counts_once(string by, bool isCreatedAgain)
    {
        await using var database = await ItemSchema.OpenAsync(ItemSchema.Items(Items));
        var items = database.Set<Item>();

        // Behind every other item in each index. By the set of numbers it goes on to the next one.
        var ahead = new Item { Id = 1, Number = by == "a set" ? ItemSchema.Counted + 1 : ItemSchema.Counted, Code = "cz", Tags = [long.MaxValue] };
        var (index, key) = by == EveryCode
            ? ("ByCode", IndexKey.In<string>([.. ItemSchema.Items(Items).Select(item => item.Code), ahead.Code]))
            : ItemSchema.SearchBy(by);
        RootHandle? first = null;
        var met = new HashSet<RootHandle>();
        var written = false;
        var isMetAgain = false;
        database.ArmReadSwitch(Take);

        var counted = await OwnThread.Run(() => items.Index(index).Count(key)).WaitAsync(TestWait.Bound);

        Assert.True(written, $"The write did not end within {TestWait.Bound} beside the count.");
        Assert.True(isMetAgain, "The count did not meet what the write put ahead of it.");
        Assert.Equal(Items, counted);

        // On the thread of the count, inside the protection of reads. The count has counted the first item when it comes to another.
        void Take(RootHandle root)
        {
            first ??= root;
            met.Add(root);

            if (written)
            {
                // Either the root of the first item once more, or one more than there are items.
                isMetAgain |= isCreatedAgain ? met.Count > Items : root == first;
            }
            else if (root != first)
            {
                written = OwnThread.Run(WriteAsync).Wait(TestWait.Bound);
            }

            database.ArmReadSwitch(Take);
        }

        async Task WriteAsync()
        {
            if (isCreatedAgain)
            {
                await items.DeleteAsync(1L);
                await items.InsertAsync(ahead);
            }
            else
            {
                await items.ReplaceAsync(ahead);
            }
        }
    }
}
