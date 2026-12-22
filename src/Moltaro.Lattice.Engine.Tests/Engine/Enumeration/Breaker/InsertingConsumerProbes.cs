using Moltaro.Lattice.Engine.Tests.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration.Breaker;

// A pass whose consumer inserts new entities of its entity type after each step it takes: the pass may return them
// (docs/decisions/queries.md, Q07.3.5), and it ends, since an insert never keeps a pass from ending and a growth restarts
// its walk at most once (docs/design/arena-protocol.md, "An enumeration"). The inserts grow the index again and again,
// and each growth puts what was inserted since ahead of the walk. The seed is fixed, so every run walks the same tables;
// past MostSteps the consumer stops taking steps, so that a pass that would not end does.
public sealed class InsertingConsumerProbes
{
    private const ulong Seed = 0x9E3779B97F4A7C15;

    private const int Present = 100;

    // The keys the consumer inserts, above those present.
    private const long FirstInserted = 10_000;

    // Many times the steps a pass of the entities present and of those inserted before the walk passes them takes.
    private const int MostSteps = 50_000;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_pass_whose_consumer_inserts_new_entities_after_each_step_ends(int insertsPerStep)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8, Seed);
        var uncounted = database.Set<IndexSchema.Uncounted>();

        for (var id = 1L; id <= Present; id++)
        {
            await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 });
        }

        var growths = 0;

        void Grew()
        {
            growths++;
            database.ArmGrowthSwitch(uncounted.EntityType, Grew);
        }

        database.ArmGrowthSwitch(uncounted.EntityType, Grew);

        var next = FirstInserted;
        var returned = new HashSet<long>();
        var ended = false;

        using (var pass = uncounted.Enumerate().GetEnumerator())
        {
            while (returned.Count < MostSteps)
            {
                if (!pass.MoveNext())
                {
                    ended = true;

                    break;
                }

                Assert.True(returned.Add(pass.Current.Id), $"The pass returned {pass.Current.Id} twice.");

                for (var insert = 0; insert < insertsPerStep; insert++)
                {
                    await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = next++, Number = 0 });
                }
            }
        }

        Assert.True(ended,
            $"After {returned.Count} steps the pass had not ended: {next - FirstInserted} entities inserted, {returned.Count(id => id >= FirstInserted)} of them returned, {returned.Count(id => id <= Present)} of the {Present} present, {growths} growths of the index.");
        Assert.True(returned.IsSupersetOf(Enumerable.Range(1, Present).Select(id => (long)id)), "The pass missed an entity present throughout.");
    }
}
