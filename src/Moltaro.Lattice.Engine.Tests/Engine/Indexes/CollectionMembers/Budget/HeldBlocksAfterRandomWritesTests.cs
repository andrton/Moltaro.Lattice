using Moltaro.Lattice.Engine.Tests.Engine.Ownership;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// The blocks held for the index nodes of one delete (docs/design/storage-and-maintenance.md, "The reserve for one delete") are
// whole after every step of random writes in a full arena. HeldBlocksAfterADeleteTests states the cases one by one; here are
// those nobody thought of: writes prepared behind a delete that took the blocks, and published, refused or withdrawn.
public sealed class HeldBlocksAfterRandomWritesTests
{
    private const int Steps = 20;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Held_blocks_are_whole_after_every_step_of_random_writes_in_a_full_arena(int seed)
    {
        await using var writes = await RandomCodedWrites.OpenAsync(seed);
        ExpectWhole("the first inserts");

        for (var step = 1; step <= Steps; step++)
        {
            ExpectWhole($"step {step}, {await writes.StepAsync()}");
        }

        while (writes.HasEntities)
        {
            await writes.DeleteOneAsync();
            ExpectWhole("a delete at the end");
        }

        OwnershipAudit.Expect(writes.Database);

        // Otherwise the steps were not what the test is for.
        Assert.True(writes is { TookHeldBlocks: > 0, PublishedBehind: > 0 },
            $"{writes.TookHeldBlocks} deletes took held blocks, and {writes.PublishedBehind} writes behind a delete were published.");

        void ExpectWhole(string after)
        {
            var missing = writes.MissingHeldBlocks();
            Assert.True(missing == 0, $"Seed {seed}, after {after}: {missing} of the blocks held for one delete are missing.");
        }
    }
}
