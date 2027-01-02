using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Enumeration;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A search or a count that a limit of a read refuses has left the protection of reads when the caller has the refusal
// (docs/design/ordered-index.md, "How a range is walked"): a drain then frees what the next write retires.
public sealed class ProtectionAfterARefusalTests
{
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(1);

    // A walk of an index over fields and one of an index over members.
    public static TheoryData<string, string> Reads =>
        new MatrixTheoryData<string, string>(["one by one", "with options", "a count"], ["the full key", "every tag"]);

    // Every reading of the clock is half the limit after the one before. So the first look at the time passes, which a count
    // makes before it walks and outside the protection, and a later one refuses a round inside it.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_refused_by_its_time_limit_has_left_the_protection(string form, string by)
    {
        var clock = new ScriptedClock { Step = TimeLimit / 2 };
        var database = await ItemSchema.OpenAsync(ItemSchema.Items(3), timeLimit: TimeLimit, timestamps: clock.Source);

        await ExpectLeftAsync(database, form, by, LatticeLimitEnum.ReadTime);
    }

    // The limit holds the keys of the entities and not one of their notes, which is measured inside the protection.
    [Theory]
    [InlineData("the full key")]
    [InlineData("every tag")]
    public async Task Search_refused_by_its_memory_limit_has_left_the_protection(string by)
    {
        var database = await ItemSchema.OpenAsync(ItemSchema.Items(3, note: 10_000), memoryLimit: 4_096);

        await ExpectLeftAsync(database, "with options", by, LatticeLimitEnum.ReadMemory);
    }

    private static async Task ExpectLeftAsync(EngineDatabase database, string form, string by, LatticeLimitEnum limit)
    {
        var (name, key) = ItemSchema.SearchBy(by);
        var items = database.Set<Item>();
        var index = items.Index(name);
        var refusal = Assert.Throws<LatticeException>(() => form switch
        {
            "one by one" => index.Find(key).Count(),
            "with options" => index.Find(key, new LatticeFindOptions()).Items.Count,
            _ => index.Count(key),
        });

        Assert.Equal((LatticeErrorEnum.ReadLimitExceeded, limit), (refusal.Error, refusal.Limit));

        await items.ReplaceAsync(Item.Of(1, ItemSchema.Counted));

        Assert.Equal(0, database.DrainedCounters().Arena.RetiredBytes);

        // Not by await using: a close waits for a read that is still inside, and the failure above would never be told.
        await database.CloseAsync().AsTask().WaitAsync(Bound);
    }
}
