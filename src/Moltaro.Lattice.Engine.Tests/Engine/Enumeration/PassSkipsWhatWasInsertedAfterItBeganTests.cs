using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration;

// A pass skips every lifetime numbered after its start, so it takes at most one step for each entity present at its
// start whatever its writers insert and delete, and its rounds stay within its steps, its room rounds and the words
// of the tables it walks (docs/design/arena-protocol.md, "An enumeration"). A change that keeps the root entry keeps
// its number, and the entity is returned. Each pass stops at a cap of one step for each entity present and one more.
public sealed class PassSkipsWhatWasInsertedAfterItBeganTests
{
    private const int Present = 100;

    private const int MostSteps = Present + 1;

    // The first key a writer inserts during a pass, above every other key of a test.
    private const long FirstInserted = 1_000_000;

    // Slots freed and drained before a pass, as many as its writer inserts, from this key on.
    private const long FirstFreed = 10_000;

    private const int FreedSlots = 2 * MostSteps;

    public static TheoryData<int> InsertsPerStep => [2, 20];

    [Theory]
    [MemberData(nameof(InsertsPerStep))]
    public async Task Pass_beside_a_consumer_that_inserts_after_each_step_returns_exactly_the_entities_present_at_its_start_within_the_rounds_of_its_walks(int insertsPerStep)
    {
        var rounds = new ReadRounds();

        await using var database = await rounds.OpenAsync(IndexSchema.Utf8, IndexSeeds.Fixed);
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var present = await InsertAsync(uncounted, 1, Present);
        var walked = WalkedTables.From(database, uncounted.EntityType);
        var inserted = FirstInserted;
        using var pass = uncounted.Enumerate().GetEnumerator();

        var (returned, ended) = rounds.Count(() => PassSteps.Take(pass, MostSteps, _ =>
        {
            for (var count = 0; count < insertsPerStep; count++)
            {
                OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = inserted++, Number = 0 }));
            }
        }));

        var ids = returned.Select(entity => entity.Id).ToList();
        var growths = walked.Growths;

        Assert.True(growths >= 1,
            $"The pass met no growth of the primary index, with {insertsPerStep} inserts after each step: at least one expected.");
        Assert.True(ended, NotEnded(ids, growths));
        Assert.Equal(present, ids.Order());
        PassRoundBound.AssertHolds(rounds.Readings, ids.Count, walked.Words());
    }

    [Fact]
    public async Task Pass_beside_a_writer_that_deletes_each_entity_it_returns_and_inserts_two_into_freed_slots_returns_exactly_the_entities_present_at_its_start()
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8, IndexSeeds.Fixed);
        var uncounted = database.Set<IndexSchema.Uncounted>();

        // The freed slots lie below every slot the entities present take, so an insert that reuses one lies below the
        // highest slot taken at the start of the pass.
        var freed = await InsertAsync(uncounted, FirstFreed, FreedSlots);
        var present = await InsertAsync(uncounted, 1, Present);

        foreach (var id in freed)
        {
            await uncounted.DeleteAsync(id);
        }

        database.DrainRetired();

        var inserted = FirstInserted;
        using var pass = uncounted.Enumerate().GetEnumerator();

        var (returned, ended) = PassSteps.Take(pass, MostSteps, entity =>
        {
            OwnThread.Wait(uncounted.DeleteAsync(entity));
            OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = inserted++, Number = 0 }));
            OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = inserted++, Number = 0 }));
        });

        var ids = returned.Select(entity => entity.Id).ToList();

        Assert.True(ended, NotEnded(ids, growths: 0));
        Assert.Equal(present, ids.Order());
    }

    [Theory]
    [MemberData(nameof(KeptEntryChanges.Kinds), MemberType = typeof(KeptEntryChanges))]
    public async Task Pass_returns_once_each_entity_present_at_its_start_that_is_changed_after_every_step(string change)
    {
        await using var database = await EngineMaster.OpenAsync(UpdateSchema.Schema, IndexSeeds.Fixed);
        var items = database.Set<UpdateItem>();
        var present = Enumerable.Range(1, Present).Select(number => $"item {number:D3}").ToList();

        foreach (var id in present)
        {
            await items.InsertAsync(UpdateSchema.Item(id));
        }

        var version = 0;
        using var pass = items.Enumerate().GetEnumerator();

        var (returned, ended) = PassSteps.Take(pass, MostSteps, _ =>
        {
            version++;

            foreach (var id in present)
            {
                OwnThread.Wait(KeptEntryChanges.Write(items, id, change, version));
            }
        });

        Assert.True(ended, $"The pass had not ended after {MostSteps} steps: it returned {returned.Count} entities.");
        Assert.Equal(present.Order(StringComparer.Ordinal), returned.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Pass_does_not_return_an_entity_whose_key_is_deleted_and_inserted_again_ahead_of_it()
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8, IndexSeeds.Fixed);
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var present = await InsertAsync(uncounted, 1, Present);
        var again = true;
        using var pass = uncounted.Enumerate().GetEnumerator();

        // After the first step every key the pass has not returned is deleted and inserted again: a lifetime of its
        // own, after the start of the pass.
        var (returned, ended) = PassSteps.Take(pass, MostSteps, first =>
        {
            if (!again)
            {
                return;
            }

            again = false;

            foreach (var id in present.Where(id => id != first.Id))
            {
                OwnThread.Wait(uncounted.DeleteAsync(id));
                OwnThread.Wait(uncounted.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 1 }));
            }
        });

        Assert.True(ended, NotEnded([.. returned.Select(entity => entity.Id)], growths: 0));
        Assert.True(returned.Count == 1,
            $"The pass returned {returned.Count - 1} entities whose key was deleted and inserted again after it began: none expected.");
    }

    [Fact]
    public Task Pass_of_a_Durable_master_reopened_from_its_store_beside_inserts_returns_exactly_the_recovered_entities() =>
        RecoveredPass.BesideInsertsAsync(new ControlledProvider());

    // The store is created by a master whose close saves no base, so the reopen replays every entity from the journal:
    // the reopen read no image of the base, as the provider counts them at each open (ControlledProvider).
    [Fact]
    public async Task Pass_of_a_Durable_master_reopened_from_its_journal_beside_inserts_returns_exactly_the_replayed_entities()
    {
        var provider = new ControlledProvider();

        await RecoveredPass.BesideInsertsAsync(provider, async schema => await provider.OpenJournalOnlyAsync(schema));

        Assert.Equal(0, provider.BaseImagesRead);
    }

    private static async Task<List<long>> InsertAsync(ILatticeSet<IndexSchema.Uncounted> uncounted, long first, int count)
    {
        var ids = new List<long>();

        for (var id = first; id < first + count; id++)
        {
            await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 });
            ids.Add(id);
        }

        return ids;
    }

    private static string NotEnded(List<long> ids, int growths) =>
        $"The pass had not ended after {MostSteps} steps, one for each of the {Present} entities present at its start and one more: " +
        $"it returned {ids.Count(id => id <= Present)} of them and {ids.Count(id => id >= FirstInserted)} inserted after it began, " +
        $"across {growths} growths of the primary index.";
}
