using Moltaro.Lattice.Access;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A read during the publications of runs inside the tree sees every entry exactly once, by key and over a
// range, forwards and backwards, across the fences of the splits at the insert point the runs make
// (docs/design/ordered-index.md, "How a range is walked"): a split publishes its parts and the parent that
// names them by one store, and a walk crosses a fence by a descent, so a reader meets the leaf before the
// split or its parts after it. ByNumber of Counted, 2,000 entities in the order of their numbers, Spacing
// apart, which fill their leaves; then 12 runs of 200 after entries spread over the tree. Two readers
// meanwhile, each in turn: the range of a run, from its head to the next entry built first, forwards or
// backwards, which holds the two entries at its ends, every entry of the run published before the read
// began, each once and in order, and no other; and a search by the key of an entry of a run published
// before. After each run the writer waits until every reader has begun a read since, so that every reader
// reads while the runs are written, however the threads are scheduled.
public sealed class ReadsAcrossARunSplitTests
{
    private const int Built = 2_000;

    private const long Spacing = 1_000;

    private const int Runs = 12;

    private const int RunLength = 200;

    private const int Readers = 2;

    [Fact]
    public async Task Reads_during_runs_inside_the_tree_see_every_entry_exactly_once_across_the_fences_of_their_splits()
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8);
        var counted = database.Set<IndexSchema.Counted>();
        var byNumber = counted.Index("ByNumber");

        for (var id = 1L; id <= Built; id++)
        {
            await counted.InsertAsync(new IndexSchema.Counted { Id = id, Number = (id - 1) * Spacing });
        }

        var heads = Enumerable.Range(0, Runs).Select(run => ((run * (Built / Runs)) + 7) * Spacing).ToArray();
        long[] runNumbers = [.. heads.SelectMany(head => Enumerable.Range(1, RunLength).Select(step => head + step))];
        var published = 0;
        var reads = new long[Readers];

        await ReadersAndWriter.RunAsync(Readers, reader => () =>
        {
            var known = Volatile.Read(ref published);
            var read = reads[reader]++;
            var head = heads[read % Runs];
            var reverse = read / Runs % 2 == 1;
            var range = IndexKey.All.Range(IndexBound.Inclusive(head), IndexBound.Inclusive(head + Spacing));
            var found = OwnThread.Wait(byNumber.FindAsync(range, new LatticeFindOptions { Reverse = reverse })).Items.Select(entity => entity.Number).ToList();

            if (reverse)
            {
                found.Reverse();
            }

            var before = runNumbers.Take(known).Where(number => number > head && number < head + Spacing).ToHashSet();

            Assert.True(found.Zip(found.Skip(1)).All(pair => pair.First < pair.Second), $"A read of the run after {head} returned an entry twice or out of order.");
            Assert.Equal((head, head + Spacing), (found[0], found[^1]));
            Assert.All(found.Skip(1).SkipLast(1), number => Assert.InRange(number, head + 1, head + RunLength));
            Assert.Subset(found.ToHashSet(), before);

            if (known > 0)
            {
                var entry = (int)(read % known);

                Assert.Equal((long)Built + 1 + entry, Assert.Single(byNumber.Find(IndexKey.Equal(runNumbers[entry]))).Id);
            }
        }, async () =>
        {
            for (var entry = 0; entry < runNumbers.Length; entry++)
            {
                await counted.InsertAsync(new IndexSchema.Counted { Id = Built + 1 + entry, Number = runNumbers[entry] });
                Volatile.Write(ref published, entry + 1);

                if ((entry + 1) % RunLength == 0)
                {
                    var seen = Enumerable.Range(0, Readers).Select(reader => Volatile.Read(ref reads[reader])).ToArray();

                    Assert.True(SpinWait.SpinUntil(() => Enumerable.Range(0, Readers).All(reader => Volatile.Read(ref reads[reader]) > seen[reader]), Bound), "A reader did not begin a read after a run.");
                }
            }
        });

        // The premise: the runs filled leaves through splits at the insert point, which leave leaves of their
        // entries alone full; a split in the middle leaves them half full.
        var leaves = IndexTree<long>.Of(database, "Counted", "ByNumber").Leaves;
        var ofRuns = runNumbers.ToHashSet();

        Assert.Contains(leaves, leaf => leaf.Count == 61 && leaf.All(ofRuns.Contains));
        Assert.All(reads, count => Assert.True(count > Runs, $"The premise: every reader read while the runs were written; one read {count} times."));
    }
}
