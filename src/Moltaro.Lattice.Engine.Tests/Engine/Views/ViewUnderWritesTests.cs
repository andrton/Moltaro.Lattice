using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views;

// A view looks its key up once, as a read by key does, and a miss is its answer (docs/design/arena-protocol.md, "What
// a read sees"), so a writer that never pauses (UnpausedWriter) cannot hold it back. After each lookup that missed, a
// view offers the switch of the engine with a default handle: the test makes a publication land there
// (PublicationAtEachTake) and counts those offers. A view of a key present throughout, which a writer of its entity
// type replaces, finds it, with a publication landing between its lookup and its take of the root.
public sealed class ViewUnderWritesTests
{
    private const long Present = 1;

    private const long Absent = 2;

    // The offers of a view that misses: one, after its one lookup.
    private const int OffersOfAMiss = 1;

    [Theory(Skip = WithoutAQuietRound.Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task View_under_a_writer_that_never_pauses_misses_a_key_absent_throughout_after_one_lookup_and_finds_a_key_present_throughout(bool itsEntityType)
    {
        await using var database = await EngineMaster.OpenAsync(IndexSchema.Utf8);
        var records = database.Set("Uncounted");

        await database.Set<IndexSchema.Uncounted>().InsertAsync(new IndexSchema.Uncounted { Id = Present, Number = 0 });

        // A publication lands at every offer until a view has offered a default handle more often than a miss does;
        // then the offers stop waiting and the writer stops, so that a view that would not end does.
        var misses = 0;
        var pastTheBound = () => Volatile.Read(ref misses) > OffersOfAMiss;

        PublicationAtEachTake.Arm(database, waits: handle =>
        {
            if (handle.Equals(default(RootHandle)))
            {
                Interlocked.Increment(ref misses);
            }

            return !pastTheBound();
        });

        var stop = false;
        var writer = UnpausedWriter.Start(database, itsEntityType, [Present], () => Volatile.Read(ref stop) || pastTheBound());

        // The key present throughout first, while the writer certainly runs.
        var views = OwnThread.Run(() => (
            Present: records.TryView(Present, static view => view["Id"].Get<long>(), out _),
            Absent: records.TryView(Absent, static view => view["Id"].Get<long>(), out _)));
        var failure = await Record.ExceptionAsync(() => views.WaitAsync(Bound));

        Volatile.Write(ref stop, true);
        await writer.WaitAsync(Bound);
        Assert.Null(failure);

        var (present, absent) = await views;

        Assert.True(present, "The view reported a key present throughout absent.");
        Assert.False(absent);
        Assert.True(misses == OffersOfAMiss,
            $"The view offered the switch with a default handle {misses} times, {OffersOfAMiss} expected: it looked its key up more than once.");
    }
}
