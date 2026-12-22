using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Primary;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Writers of Uncounted (IndexSchema) that never pause, for the probes of reads under writes, each on a thread of its
// own with keys of its own, beside one that replaces the stable entities again and again. Every insert carries its
// writer and its serial in Number (TagOf), and a writer notes the last serial of a write before it submits it
// (Submitted), so that a probe can tell the inserts begun after a moment. The index hashes with Seed, under which the
// keys of CollidingKeys share one hash and one chain. A writer stops at its stop or after MostInserts.
internal sealed class TaggedWriters
{
    public const ulong Seed = 0;

    // Stable entities: the ordinary keys 1 to StableOrdinary and the first StableColliding colliding keys, never
    // deleted.
    public const int StableOrdinary = 200;

    public const int StableColliding = 8;

    public const int Stable = StableOrdinary + StableColliding;

    // The Number of a tagged insert is TagSpan times its writer plus one, plus its serial; below TagSpan, a replace.
    public const long TagSpan = 1_000_000_000;

    // The Number of what a probe inserts beside the writers to grow the index, and its first key and most inserts,
    // apart from every key of the writers.
    public const long ConsumerNumber = -1;

    public const long FirstConsumerKey = 900_000_000;

    public const int MostConsumerInserts = 100_000;

    private const int MostInserts = 20_000;

    private const long FirstFresh = 10_000_000;

    private const long FreshSpan = 1_000_000;

    // Of each writer of colliding keys, and of each writer of the same keys.
    private const int OwnKeys = 16;

    // The colliding keys: the stable ones, then those of the writers, then the absent ones.
    private static readonly long[] Colliding = CollidingKeys.Of(StableColliding + (3 * OwnKeys) + AbsentColliding);

    private const int AbsentColliding = 8;

    private readonly long[] _submitted;

    private readonly Task _running;

    private TaggedWriters(long[] submitted, Task running)
    {
        _submitted = submitted;
        _running = running;
    }

    public static TheoryData<string> Kinds => ["single inserts", "batches", "colliding keys", "the same keys again"];

    public static IEnumerable<long> StableKeys =>
        Enumerable.Range(1, StableOrdinary).Select(id => (long)id).Concat(Colliding[..StableColliding]);

    // Keys no writer ever inserts: ordinary ones and colliding ones, which share the chain of the colliding writers.
    public static IEnumerable<long> AbsentKeys =>
        Enumerable.Range(1, AbsentColliding).Select(id => FirstFresh - id).Concat(Colliding[^AbsentColliding..]);

    public Task Running => _running;

    public static async Task FillAsync(ILatticeSet<IndexSchema.Uncounted> uncounted)
    {
        foreach (var id in StableKeys)
        {
            await uncounted.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 });
        }
    }

    // The serial each writer noted last, read now.
    public long[] Submitted()
    {
        var submitted = new long[_submitted.Length];

        for (var writer = 0; writer < submitted.Length; writer++)
        {
            submitted[writer] = Volatile.Read(ref _submitted[writer]);
        }

        return submitted;
    }

    // The steps a pass may take once the serials given are noted: one for each stable entity and each insert noted, and
    // one more.
    public static long MostSteps(long[] submitted) => Stable + submitted.Sum() + 1;

    // A pass that took a step at most up to the cap returned each stable entity once, no key twice, and no insert begun
    // after the serials noted as it began.
    public static void AssertPass(List<IndexSchema.Uncounted> returned, long[] noted, long cap, bool ended)
    {
        var ids = returned.Select(entity => entity.Id).ToList();
        var stable = StableKeys.ToHashSet();
        var late = returned.Where(entity => !stable.Contains(entity.Id) && BegunAfter(entity.Number, noted)).ToList();

        Assert.True(ended, $"The pass had not ended after {cap} steps, one for each stable entity and each insert noted before it began, and one more.");
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.True(stable.IsSubsetOf(ids), $"The pass missed {stable.Count(id => !ids.Contains(id))} stable entities.");
        Assert.True(late.Count == 0,
            $"The pass returned {late.Count} entities inserted after it began, the first {late.FirstOrDefault()?.Id} with Number {late.FirstOrDefault()?.Number}.");
    }

    public static TaggedWriters Start(ILatticeDatabase database, string kind, Func<bool> stopped)
    {
        var writers = kind == "single inserts" ? 4 : 3;
        var submitted = new long[writers];
        var tasks = new List<Task>
        {
            OwnThread.Run(() => Replace(database, stopped)),
        };

        for (var writer = 0; writer < writers; writer++)
        {
            var own = writer;
            tasks.Add(OwnThread.Run(() => Write(database, kind, own, submitted, stopped)));
        }

        return new TaggedWriters(submitted, Task.WhenAll(tasks));
    }

    private static void Write(ILatticeDatabase database, string kind, int writer, long[] submitted, Func<bool> stopped)
    {
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var serial = 0L;
        var fresh = FirstFresh + (writer * FreshSpan);
        var inserted = new Queue<long>();
        var own = kind == "colliding keys"
            ? Colliding[(StableColliding + (writer * OwnKeys))..(StableColliding + ((writer + 1) * OwnKeys))]
            : [.. Enumerable.Range(0, OwnKeys).Select(index => fresh + FreshSpan - 1 - index)];
        var present = false;

        IndexSchema.Uncounted Tagged(long id) => new() { Id = id, Number = ((writer + 1) * TagSpan) + Note(++serial) };

        long Note(long value)
        {
            Volatile.Write(ref submitted[writer], value);

            return value;
        }

        while (!stopped() && serial < MostInserts)
        {
            switch (kind)
            {
                case "single inserts":
                    OwnThread.Wait(uncounted.InsertAsync(Tagged(fresh)));
                    inserted.Enqueue(fresh++);

                    if (inserted.Count > 2)
                    {
                        OwnThread.Wait(uncounted.DeleteAsync(inserted.Dequeue()));
                        inserted.Dequeue();
                    }

                    break;

                case "batches":
                    {
                        using var batch = database.CreateWriteBatch();

                        for (var member = 0; member < 32; member++)
                        {
                            batch.Insert(Tagged(fresh));
                            inserted.Enqueue(fresh++);
                        }

                        for (var member = 0; member < 16 && inserted.Count > 32; member++)
                        {
                            batch.Delete<IndexSchema.Uncounted, long>(inserted.Dequeue());
                        }

                        OwnThread.Wait(batch.CommitAsync());

                        break;
                    }

                case "colliding keys":
                    {
                        // All of its keys in one batch, then their deletes in the next.
                        using var batch = database.CreateWriteBatch();

                        foreach (var id in own)
                        {
                            if (present)
                            {
                                batch.Delete<IndexSchema.Uncounted, long>(id);
                            }
                            else
                            {
                                batch.Insert(Tagged(id));
                            }
                        }

                        OwnThread.Wait(batch.CommitAsync());
                        present = !present;

                        break;
                    }

                default:
                    // Each of its keys inserted, then deleted and inserted again: a new lifetime of the same key.
                    foreach (var id in own)
                    {
                        if (present)
                        {
                            OwnThread.Wait(uncounted.DeleteAsync(id));
                        }

                        OwnThread.Wait(uncounted.InsertAsync(Tagged(id)));
                    }

                    present = true;

                    break;
            }
        }
    }

    // Replaces each stable entity in turn, with a Number below TagSpan.
    private static void Replace(ILatticeDatabase database, Func<bool> stopped)
    {
        var uncounted = database.Set<IndexSchema.Uncounted>();
        var stable = StableKeys.ToArray();

        for (var number = 1L; !stopped() && number < MostInserts; number++)
        {
            OwnThread.Wait(uncounted.ReplaceAsync(new IndexSchema.Uncounted { Id = stable[number % stable.Length], Number = number }));
        }
    }

    // Whether the insert of an entity of a writer or of a probe began after the serials noted.
    private static bool BegunAfter(long number, long[] noted)
    {
        if (number == ConsumerNumber)
        {
            return true;
        }

        var (writer, serial) = TagOf(number);

        return serial > noted[writer];
    }

    private static (int Writer, long Serial) TagOf(long number) => ((int)(number / TagSpan) - 1, number % TagSpan);
}
