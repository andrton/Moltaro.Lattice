using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Views;
using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.TaggedWriters;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following.Breaker;

// Reads on a child that applies the writes of a master whose writers never pause (TaggedWriters), so that the child's
// clock moves with every transaction it applies. A child numbers what it applies in the order it applies it
// (docs/design/arena-protocol.md, "An enumeration"):
// - a pass returns each stable entity once, no key twice, and no insert the master began after the pass began, through
//   a growth of the child's index that inserts of the master force halfway; it stops one step past the bound;
// - a view finds every stable key and misses an absent one after one lookup, while the master grows the index;
// - a pass returns once each entity the master replaces, assigns a field of or edits a collection of after every step.
public sealed class ChildMarkProbes
{
    private const int Growths = 3;

    // The entities each of which the master changes after every step.
    private const int ChangedPresent = 50;

    // The entities of one batch of the inserts that grow the child's index. How many a growth takes is chance, up to tens
    // of thousands, and each batch is waited for on the child.
    private const int GrowthBatch = 1_000;

    [Theory]
    [MemberData(nameof(TaggedWriters.Kinds), MemberType = typeof(TaggedWriters))]
    public async Task A_pass_on_a_child_returns_each_stable_entity_once_and_no_insert_its_master_began_after_it_began(string writers)
    {
        var (master, child) = await OpenAsync();

        await using (master)
        await using (child)
        {
            var local = child.Set<IndexSchema.Uncounted>();
            var growths = GrowthCount.From(child, local.EntityType);
            var stop = false;
            var running = TaggedWriters.Start(master, writers, () => Volatile.Read(ref stop));

            var taking = OwnThread.Run(() =>
            {
                NextPosition.OrEnd(child, running.Running);

                using var pass = local.Enumerate().GetEnumerator();

                // Noted after the pass took its mark: the child applies an insert noted later after it.
                var submitted = running.Submitted();
                var most = TaggedWriters.MostSteps(submitted);
                var returned = new List<IndexSchema.Uncounted>();
                var consumer = FirstConsumerKey;

                while (returned.Count < most)
                {
                    if (returned.Count == TaggedWriters.Stable / 2 && consumer == FirstConsumerKey)
                    {
                        var before = growths();

                        do
                        {
                            Assert.True(consumer < FirstConsumerKey + MostConsumerInserts, "The child's primary index did not grow.");

                            using var batch = master.CreateWriteBatch();

                            for (var member = 0; member < GrowthBatch; member++)
                            {
                                batch.Insert(new IndexSchema.Uncounted { Id = consumer++, Number = ConsumerNumber });
                            }

                            var written = OwnThread.Wait(batch.CommitAsync());
                            OwnThread.Wait(child.WaitForPositionAsync(written.Position));
                        }
                        while (growths() == before);
                    }

                    NextPosition.OrEnd(child, running.Running);

                    if (!pass.MoveNext())
                    {
                        return (returned, submitted, most, Ended: true);
                    }

                    returned.Add(pass.Current);
                }

                return (returned, submitted, most, Ended: false);
            });

            var failure = await Record.ExceptionAsync(() => taking.WaitAsync(Bound));

            Volatile.Write(ref stop, true);
            await running.Running.WaitAsync(Bound);
            Assert.Null(failure);

            var (entities, noted, cap, ended) = await taking;

            TaggedWriters.AssertPass(entities, noted, cap, ended);
        }
    }

    [Theory]
    [MemberData(nameof(TaggedWriters.Kinds), MemberType = typeof(TaggedWriters))]
    public async Task Views_on_a_child_find_every_stable_key_and_miss_an_absent_key_after_one_lookup(string writers)
    {
        var (master, child) = await OpenAsync();

        await using (master)
        await using (child)
        {
            var growths = GrowthCount.From(child, child.Set("Uncounted").EntityType);

            // Only the views read on the child.
            var views = TaggedKeyViews.Counting(child);
            var stop = false;
            var running = TaggedWriters.Start(master, writers, () => Volatile.Read(ref stop));
            var grower = OwnThread.Run(() =>
            {
                var inserts = master.Set<IndexSchema.Uncounted>();

                for (var id = FirstConsumerKey; !Volatile.Read(ref stop) && growths() < Growths && id < FirstConsumerKey + MostConsumerInserts; id++)
                {
                    OwnThread.Wait(inserts.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = ConsumerNumber }));
                }
            });
            var viewing = views.Start(() => growths() >= Growths);

            var failure = await Record.ExceptionAsync(() => viewing.WaitAsync(Bound));

            Volatile.Write(ref stop, true);
            await running.Running.WaitAsync(Bound);
            await grower.WaitAsync(Bound);
            Assert.Null(failure);

            Assert.True(growths() >= 1, "The child's index did not grow while the views ran.");
            views.AssertEachLookedUpOnce(await viewing);
        }
    }

    // After every step the master changes each entity present and inserts a new one, and the child applies them before
    // the next step: a change keeps the entry and its number on the child as on the master.
    [Theory]
    [MemberData(nameof(KeptEntryChanges.Kinds), MemberType = typeof(KeptEntryChanges))]
    public async Task A_pass_on_a_child_returns_once_each_entity_its_master_changes_after_every_step(string change)
    {
        var seed = new EngineTestInputs { IndexSeed = TaggedWriters.Seed };

        await using var master = await ReplicationNodes.OpenMasterAsync(UpdateSchema.Schema, seed);
        var items = master.Set<UpdateItem>();
        var present = Enumerable.Range(1, ChangedPresent).Select(number => $"item {number:D3}").ToList();

        foreach (var id in present)
        {
            await items.InsertAsync(UpdateSchema.Item(id));
        }

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, seed);

        await child.WaitForPositionAsync(master.Position);

        var version = 0;
        using var pass = child.Set<UpdateItem>().Enumerate().GetEnumerator();

        var (returned, ended) = await OwnThread.Run(() => PassSteps.Take(pass, ChangedPresent + 1, _ =>
        {
            version++;
            OwnThread.Wait(items.InsertAsync(UpdateSchema.Item($"new {version:D3}")));

            foreach (var id in present)
            {
                OwnThread.Wait(KeptEntryChanges.Write(items, id, change, version));
            }

            OwnThread.Wait(child.WaitForPositionAsync(master.Position));
        }));

        Assert.True(ended, $"The pass had not ended after {ChangedPresent + 1} steps: it returned {returned.Count} entities.");
        Assert.Equal(present, returned.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    // A master filled with the stable entities and a child that has applied them, both hashing with the seed of the
    // colliding keys.
    private static async Task<(EngineDatabase Master, EngineDatabase Child)> OpenAsync()
    {
        var seed = new EngineTestInputs { IndexSeed = TaggedWriters.Seed };
        var master = await ReplicationNodes.OpenMasterAsync(IndexSchema.Utf8, seed);

        await TaggedWriters.FillAsync(master.Set<IndexSchema.Uncounted>());

        var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, seed);

        await child.WaitForPositionAsync(master.Position);

        return (master, child);
    }
}
