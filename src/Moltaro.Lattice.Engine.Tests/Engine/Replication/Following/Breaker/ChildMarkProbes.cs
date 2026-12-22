using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.PartialUpdates;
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
    private const long ConsumerNumber = -1;

    private const long FirstConsumerKey = 900_000_000;

    private const int MostConsumerInserts = 100_000;

    private const int Growths = 3;

    private const int MostRounds = 2_000;

    // The entities each of which the master changes after every step.
    private const int ChangedPresent = 50;

    public static TheoryData<string> Changes => ["a replace", "a field assignment", "a collection edit"];

    [Theory]
    [MemberData(nameof(TaggedWriters.Kinds), MemberType = typeof(TaggedWriters))]
    public async Task A_pass_on_a_child_returns_each_stable_entity_once_and_no_insert_its_master_began_after_it_began(string writers)
    {
        var (master, child) = await OpenAsync();

        await using (master)
        await using (child)
        {
            var inserts = master.Set<IndexSchema.Uncounted>();
            var local = child.Set<IndexSchema.Uncounted>();
            var growths = CountGrowths(child, local.EntityType);
            var stop = false;
            var running = TaggedWriters.Start(master, writers, () => Volatile.Read(ref stop));

            var taking = OwnThread.Run(() =>
            {
                AppliedOrEnd(child, running);

                using var pass = local.Enumerate().GetEnumerator();

                // Noted after the pass took its mark: the child applies an insert noted later after it.
                var submitted = running.Submitted();
                var most = TaggedWriters.Stable + TaggedWriters.InsertsUpTo(submitted) + 1;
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
                            var written = OwnThread.Wait(inserts.InsertAsync(new IndexSchema.Uncounted { Id = consumer++, Number = ConsumerNumber }));
                            OwnThread.Wait(child.WaitForPositionAsync(written.Position));
                        }
                        while (growths() == before);
                    }

                    AppliedOrEnd(child, running);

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
            var ids = entities.Select(entity => entity.Id).ToList();
            var stable = TaggedWriters.StableKeys.ToHashSet();
            var late = entities.Where(entity => !stable.Contains(entity.Id) && BegunAfter(entity.Number, noted)).ToList();

            Assert.True(ended, $"The pass had not ended after {cap} steps, one for each stable entity and each insert noted before it began, and one more.");
            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.True(stable.IsSubsetOf(ids), $"The pass missed {stable.Count(id => !ids.Contains(id))} stable entities.");
            Assert.True(late.Count == 0,
                $"The pass returned {late.Count} entities inserted after it began, the first {late.FirstOrDefault()?.Id} with Number {late.FirstOrDefault()?.Number}.");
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
            var records = child.Set("Uncounted");
            var growths = CountGrowths(child, records.EntityType);

            // Only the views read on the child: every offer of its switch is one of theirs.
            var misses = 0;
            var hits = 0;

            void Offer(RootHandle handle)
            {
                if (handle.Equals(default(RootHandle)))
                {
                    Interlocked.Increment(ref misses);
                }
                else
                {
                    Interlocked.Increment(ref hits);
                }

                child.ArmReadSwitch(Offer);
            }

            child.ArmReadSwitch(Offer);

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
            var stable = TaggedWriters.StableKeys.ToArray();
            var absent = TaggedWriters.AbsentKeys.ToArray();

            var viewing = OwnThread.Run(() =>
            {
                var (found, missed, rounds) = (0, 0, 0);

                while (rounds < MostRounds && (rounds == 0 || growths() < Growths))
                {
                    rounds++;

                    foreach (var id in stable)
                    {
                        if (records.TryView(id, static view => view["Id"].Get<long>(), out var seen) && seen == id)
                        {
                            found++;
                        }
                    }

                    foreach (var id in absent)
                    {
                        if (!records.TryView(id, static view => view["Id"].Get<long>(), out _))
                        {
                            missed++;
                        }
                    }
                }

                return (found, missed, rounds);
            });

            var failure = await Record.ExceptionAsync(() => viewing.WaitAsync(Bound));

            Volatile.Write(ref stop, true);
            await running.Running.WaitAsync(Bound);
            await grower.WaitAsync(Bound);
            Assert.Null(failure);

            var (foundCount, missedCount, roundCount) = await viewing;

            Assert.True(growths() >= 1, "The child's index did not grow while the views ran.");
            Assert.Equal(roundCount * stable.Length, foundCount);
            Assert.Equal(roundCount * absent.Length, missedCount);
            Assert.Equal(roundCount * stable.Length, Volatile.Read(ref hits));
            Assert.True(Volatile.Read(ref misses) == roundCount * absent.Length,
                $"The views offered the switch with a default handle {misses} times, once for each of the {roundCount * absent.Length} views of an absent key expected.");
        }
    }

    // After every step the master changes each entity present and inserts a new one, and the child applies them before
    // the next step: a change keeps the entry and its number on the child as on the master.
    [Theory]
    [MemberData(nameof(Changes))]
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
                OwnThread.Wait(Change(items, id, change, version));
            }

            OwnThread.Wait(child.WaitForPositionAsync(master.Position));
        }));

        Assert.True(ended, $"The pass had not ended after {ChangedPresent + 1} steps: it returned {returned.Count} entities.");
        Assert.Equal(present, returned.Select(item => item.Id).Order(StringComparer.Ordinal));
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

    // The growths of the child's primary index from now on.
    private static Func<int> CountGrowths(EngineDatabase child, LatticeEntityType entityType)
    {
        var growths = 0;

        void Grew()
        {
            Interlocked.Increment(ref growths);
            child.ArmGrowthSwitch(entityType, Grew);
        }

        child.ArmGrowthSwitch(entityType, Grew);

        return () => Volatile.Read(ref growths);
    }

    private static bool BegunAfter(long number, long[] noted)
    {
        if (number == ConsumerNumber)
        {
            return true;
        }

        var (writer, serial) = TaggedWriters.TagOf(number);

        return serial > noted[writer];
    }

    // Waits until the child applies a transaction more, or the writers of its master have stopped.
    private static void AppliedOrEnd(EngineDatabase child, TaggedWriters running)
    {
        var seen = child.Position;

        Assert.True(SpinWait.SpinUntil(() => !child.Position.Equals(seen) || running.Finished, Bound), "The child applied nothing more.");
    }
}
