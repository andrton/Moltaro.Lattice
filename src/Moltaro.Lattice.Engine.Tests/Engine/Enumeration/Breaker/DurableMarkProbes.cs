using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration.Breaker;

// Passes of a Durable master, which numbers each insert as its journal encodes it and sets the mark of a pass to the
// last number it gave only once the store confirmed it (docs/design/arena-protocol.md, "An enumeration"): beside
// writers that never pause after a reopen from its base and from its journal, beside a group whose commit fails
// definitely and gives back the numbers it took, beside an insert that waits for a unique claim, and beside changes
// that keep the entry.
public sealed class DurableMarkProbes
{
    private const int Present = 100;

    private const int Group = 16;

    public static TheoryData<string> Changes => ["a replace", "a field assignment", "a collection edit"];

    [Fact]
    public Task A_pass_of_a_master_reopened_from_its_base_beside_writers_that_never_pause_returns_each_stable_entity_once_and_no_later_insert() =>
        PassBesideDurableWriters.RunAsync(new ControlledProvider());

    [Fact]
    public async Task A_pass_of_a_master_reopened_from_its_journal_beside_writers_that_never_pause_returns_each_stable_entity_once_and_no_later_insert()
    {
        var provider = new ControlledProvider();

        await PassBesideDurableWriters.RunAsync(provider, async schema => await provider.OpenJournalOnlyAsync(schema));

        Assert.Equal(0, provider.BaseImagesRead);
    }

    // A group of inserts is held in its commit as the pass begins, and a group queued behind it waits prepared. The
    // held group then fails definitely, and the queued one is numbered from the same last number: with the numbers the
    // failed group gave back. Inserts after the pass began follow each step.
    [Fact]
    public async Task A_pass_beside_a_group_that_fails_definitely_returns_each_present_entity_once_and_no_insert_after_it_began()
    {
        var provider = new ControlledProvider();

        await using var master = EngineDatabase.Create(provider.Options(DurableSchema.Compile()),
            new EngineTestInputs { DisableBackgroundMaintenance = true });

        await master.OpenAsync().AsTask().WaitAsync(Bound);

        var items = master.Set("Item");

        await CommitAsync(master, items, warehouse: 1, Present);

        using var held = new HeldEngineCallback();
        var commits = 0;

        provider.Committing = async _ =>
        {
            if (Interlocked.Increment(ref commits) == 1)
            {
                await held.HoldAsync();

                throw new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back.");
            }
        };

        var failing = CommitAsync(master, items, warehouse: 2, Group);

        await held.ReachedAsync(failing);

        var queued = CommitAsync(master, items, warehouse: 3, Group);

        using var pass = items.Enumerate().GetEnumerator();

        held.Release();
        Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => failing.WaitAsync(Bound))).Error);
        await queued.WaitAsync(Bound);

        // One step for each entity present, and for each of the queued group, prepared before the pass began.
        var product = 0;
        var (returned, ended) = await OwnThread.Run(() => PassSteps.Take(pass, Present + Group + 1, _ =>
            OwnThread.Wait(items.InsertAsync(Item(items, 4, ++product)))));

        var keys = returned.Select(item => (Warehouse: item.Get<int>("Warehouse"), Product: item.Get<int>("Product"))).ToList();

        Assert.True(ended, $"The pass had not ended after {Present + Group + 1} steps: it returned {keys.Count(key => key.Warehouse == 4)} entities inserted after it began.");
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, Present), keys.Where(key => key.Warehouse == 1).Select(key => key.Product).Order());
        Assert.DoesNotContain(keys, key => key.Warehouse is 2 or 4);
    }

    // An insert holds the claim of a unique value in a commit held as the pass begins, and a second insert of the same
    // value waits for the claim, prepared again once the first fails definitely and publishes after the pass began.
    // Inserts after the pass began follow each step.
    [Fact]
    public async Task A_pass_beside_an_insert_that_waits_for_a_unique_claim_returns_each_present_entity_once_and_no_insert_after_it_began()
    {
        var provider = new ControlledProvider();

        await using var master = EngineDatabase.Create(provider.Options(UpdateSchema.Schema),
            new EngineTestInputs { DisableBackgroundMaintenance = true });

        await master.OpenAsync().AsTask().WaitAsync(Bound);

        var items = master.Set<UpdateItem>();
        var present = Enumerable.Range(1, Present).Select(number => $"item {number:D3}").ToList();

        foreach (var id in present)
        {
            await items.InsertAsync(UpdateSchema.Item(id));
        }

        using var held = new HeldEngineCallback();
        var commits = 0;

        provider.Committing = async _ =>
        {
            if (Interlocked.Increment(ref commits) == 1)
            {
                await held.HoldAsync();

                throw new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back.");
            }
        };

        var claiming = items.InsertAsync(Claimant("claim a")).AsTask();

        await held.ReachedAsync(claiming);

        var waiting = items.InsertAsync(Claimant("claim b")).AsTask();

        using var pass = items.Enumerate().GetEnumerator();

        held.Release();
        Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => claiming.WaitAsync(Bound))).Error);
        Assert.True((await waiting.WaitAsync(Bound)).Changed);

        var inserted = 0;
        var (returned, ended) = await OwnThread.Run(() => PassSteps.Take(pass, Present + 2, _ =>
            OwnThread.Wait(items.InsertAsync(UpdateSchema.Item($"new {++inserted:D3}")))));

        var ids = returned.Select(item => item.Id).ToList();

        Assert.True(ended, $"The pass had not ended after {Present + 2} steps: it returned {ids.Count(id => id.StartsWith("new", StringComparison.Ordinal))} entities inserted after it began.");
        Assert.Equal(present, ids.Where(id => id.StartsWith("item", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(ids, id => id.StartsWith("new", StringComparison.Ordinal) || id == "claim a");
    }

    // The store is reopened from its journal, which holds the inserts and one change of each entity; then each is
    // changed after every step of a pass, beside an insert of a new key after every step.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_pass_of_a_master_reopened_from_its_journal_returns_once_each_entity_changed_after_every_step(string change)
    {
        var provider = new ControlledProvider();
        var present = Enumerable.Range(1, Present).Select(number => $"item {number:D3}").ToList();

        await using (var created = await provider.OpenJournalOnlyAsync(UpdateSchema.Schema))
        {
            var creating = created.Set<UpdateItem>();

            foreach (var id in present)
            {
                await creating.InsertAsync(UpdateSchema.Item(id));
                await Change(creating, id, change, 0);
            }
        }

        await using var reopened = await provider.OpenJournalOnlyAsync(UpdateSchema.Schema);
        var items = reopened.Set<UpdateItem>();
        var version = 0;
        using var pass = items.Enumerate().GetEnumerator();

        var (returned, ended) = await OwnThread.Run(() => PassSteps.Take(pass, Present + 1, _ =>
        {
            version++;
            OwnThread.Wait(items.InsertAsync(UpdateSchema.Item($"new {version:D3}")));

            foreach (var id in present)
            {
                OwnThread.Wait(Change(items, id, change, version));
            }
        }));

        Assert.Equal(0, provider.BaseImagesRead);
        Assert.True(ended, $"The pass had not ended after {Present + 1} steps: it returned {returned.Count} entities.");
        Assert.Equal(present, returned.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    private static async Task CommitAsync(ILatticeDatabase database, ILatticeSet items, int warehouse, int count)
    {
        using var batch = database.CreateWriteBatch();

        for (var product = 1; product <= count; product++)
        {
            batch.Insert(Item(items, warehouse, product));
        }

        await batch.CommitAsync();
    }

    private static ValueTask<LatticeWriteResult> Change(ILatticeSet<UpdateItem> items, string id, string change, int version)
    {
        if (change == "a replace")
        {
            var item = UpdateSchema.Item(id);

            item.Data = [(byte)version];

            return items.ReplaceAsync(item);
        }

        var update = items.CreateUpdate(id);

        if (change == "a field assignment")
        {
            update.Assign("Data", new[] { (byte)version });
        }
        else
        {
            update.ListAppend("Scores", version);
        }

        return update.CommitAsync();
    }

    private static UpdateItem Claimant(string id)
    {
        var item = UpdateSchema.Item(id);

        item.Login = "claimed";

        return item;
    }

    private static LatticeRecord Item(ILatticeSet items, int warehouse, int product) => new(items.EntityType)
    {
        ["Warehouse"] = warehouse,
        ["Product"] = product,
        ["Quantity"] = product,
    };
}
