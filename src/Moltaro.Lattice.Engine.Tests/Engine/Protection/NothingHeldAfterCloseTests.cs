using System.Globalization;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Text;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// A closed database lets go of what it held (EngineDatabase, "The close": the close frees the arena once
// nothing can reach it any more, and every operation afterwards is ObjectDisposedException, so nothing of
// the open database is used again). An application may keep a closed instance alive, as a field of an
// object that outlives it; the instance then holds none of its parts: not its sets, not the primary index
// of an entity type, not its write coordinator, not its table of root entries, not its text table and
// nothing of the store of the arrays released after the reads.
// - The parts a test can reach are held by weak references: the sets the instance gives out, and two
//   delegates of the switches of the tests, which only the part they are given to references until it
//   runs them, the hold of the next growth in the primary index of Place and the hold of the next refused
//   write in the write coordinator (EngineDatabase.ArmGrowthSwitch, ArmWaitSwitch). Neither runs:
//   nothing grows and nothing is refused after they are given.
// - The parts no test can reach are measured: the managed memory the whole process holds after a full
//   garbage collection, with the instance open, closed and let go of. 200,000 places, each with a text of
//   its own, take several MiB of managed memory in the table of root entries, the primary index and the
//   slots and buckets of the text table; once closed, the instance holds less than one MiB more than none.
// - The store of the arrays released after the reads, which keeps an array a structure replaced until the
//   reads that could hold it have left, belongs to the budget, which the closed instance keeps; the test
//   asks the budget how many places the store has. Under a held read the store grows with every leaf of
//   the text locator a write replaces, and a close that follows the read's leaving with no look and no
//   maintenance step in between finds all of them still waiting: it releases them and lets the store go,
//   so that it has no place left.
//
// The memory is measured in a process where nothing else runs: the test starts this executable for the one
// measurement and asserts how it ended. In a process that runs other tests, the shared array pools
// (ArrayPool<T>.Shared) hold arrays those tests rented, and they let go of some of them after a garbage
// collection of the second generation, on the finalizer thread, once an array has lain unused for a time
// that depends on the memory load of the machine. The full collection of one measurement can start such a
// trim, and what it lets go of, an array larger than one MiB among them, is then counted between two
// measurements as memory the closed instance held. In a process of its own the pools hold only the small
// arrays of the measurement.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class NothingHeldAfterCloseTests
{
    private const int Places = 200_000;

    private const long Mebibyte = 1024 * 1024;

    // The pages of 64 text IDs the depots written under the held read fill, one text at a time.
    private const int HandingPages = 64;

    [Fact]
    public async Task Closed_instance_that_is_kept_alive_holds_neither_its_sets_nor_its_primary_indexes_nor_its_write_coordinator()
    {
        var database = await EngineMaster.OpenAsync(TextSchema.Utf8, StoppedClocks());
        var parts = WriteAndReference(database);

        await database.CloseAsync();

        await ExpectNoneHeldAsync(parts);
        GC.KeepAlive(database);
    }

    // A Durable master also has a store, a checkpoint and its own work on them, and after a fault the release of the
    // store, which the close waits for.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closed_Durable_instance_that_is_kept_alive_holds_none_of_its_parts_also_after_a_fault(bool faulted)
    {
        var provider = new ControlledProvider();
        var database = EngineDatabase.Create(provider.Options(TextSchema.Utf8), StoppedClocks());
        await database.OpenAsync().AsTask().WaitAsync(Bound);
        var parts = WriteAndReference(database);
        if (faulted)
        {
            provider.Committing = _ => throw new LatticeException(LatticeErrorEnum.LeadershipLost, "The session ended.");
            provider.Confirming = _ => Task.FromResult(false);
            await Assert.ThrowsAsync<LatticeException>(() => database.Set<TextSchema.Depot>().InsertAsync(Depot(1)).AsTask().WaitAsync(Bound));
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, database.State);
        }

        await database.CloseAsync().AsTask().WaitAsync(Bound);

        await ExpectNoneHeldAsync(parts);
        GC.KeepAlive(database);
    }

    // A child also has the follower of its master, which reaches the arena, the indexes and the text table by itself.
    [Fact]
    public async Task Closed_child_that_is_kept_alive_holds_neither_its_follower_nor_its_arena_nor_its_indexes_nor_its_text_table()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(IndexSchema.Utf8);
        await master.Set<IndexSchema.Ranked>().InsertAsync(new IndexSchema.Ranked { Id = 1, Number = 1, Login = "one", Region = "North" });
        var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, StoppedClocks());
        await child.Set<IndexSchema.Ranked>().InsertAsync(new IndexSchema.Ranked { Id = 2, Number = 2, Login = "two", Region = "South" });
        var parts = ReferenceChild(child);

        await child.CloseAsync().AsTask().WaitAsync(Bound);

        await ExpectNoneHeldAsync(parts);
        GC.KeepAlive(child);
    }

    // A child whose master is away spends its time in the pause between two attempts to reach it. The pause ends with the
    // close and leaves no timer.
    [Fact]
    public async Task Child_closed_while_it_waits_for_its_next_attempt_closes_at_once_and_holds_none_of_its_parts()
    {
        var pause = TimeSpan.FromSeconds(3);
        var time = new ControlledTime();
        await using var master = await Returning.OpenMasterAsync();
        await Returning.InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, pause, pause), StoppedClocks(time));
        var parts = ReferenceChild(child);
        link.Cut(refusing: true);
        await link.AttemptAsync(2);
        await Eventually.HoldsAsync(() => time.HasTimerDueIn(pause), "The child does not pause before its next attempt.");

        await child.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(0, time.LiveTimers);
        await ExpectNoneHeldAsync(parts);
        GC.KeepAlive(child);
    }

    // The master has taken the child back, and the child closes before it follows its master again: the new connection is
    // attached after the close has ended the locks and the waits. Each attempt arms a timer for its connect, one for the
    // answer and one for what follows it, and is held where it ends the last one.
    [Fact]
    public async Task Child_closed_between_the_answer_of_its_master_and_its_return_holds_none_of_its_parts()
    {
        var pause = TimeSpan.FromSeconds(3);
        var attempts = new ControlledTime();
        using var answered = new HeldEngineCallback();
        var followed = 0;
        var asked = 0;
        await using var master = await Returning.OpenMasterAsync();
        await Returning.InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromMaster = async (pass, frame) =>
        {
            if (pass.Number == 2 && frame.Kind == FrameKindEnum.LoadEnd)
            {
                await Eventually.HoldsAsync(() => attempts.ArmCount == asked + 3, "The child does not wait for what follows the answer.");
                attempts.OnNextDisposal(answered.Hold);
            }

            return frame;
        };
        var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, pause, pause),
            StoppedClocks(delivery: attempts, following: () => followed++));
        var parts = ReferenceChild(child);
        parts.Add(ReferenceClock(child));
        link.Cut(refusing: true);
        await Eventually.HoldsAsync(() => attempts.HasTimerDueIn(pause), "The child does not pause before its next attempt.");
        asked = attempts.ArmCount;
        link.Refusing = false;
        attempts.Advance(pause);
        attempts.DeliverDueTimers();
        await answered.ReachedAsync();

        var closing = child.CloseAsync().AsTask();
        answered.Release();
        await closing.WaitAsync(Bound);

        Assert.True(followed == 2, "The child did not attach the connection of its return.");
        await ExpectNoneHeldAsync(parts);
        GC.KeepAlive(child);
    }

    // Each depot is written on its own, so that its text is published before the next one copies the leaf of
    // its page: every leaf a page outgrows on its way to 64 IDs could be held by a read and is handed over to
    // wait. No look and no maintenance step runs between the last write and the close.
    [Fact]
    public async Task Closed_instance_that_is_kept_alive_holds_nothing_of_the_store_of_the_arrays_that_waited_for_the_reads()
    {
        var database = await EngineMaster.OpenAsync(TextSchema.Utf8, new EngineTestInputs { DisableBackgroundMaintenance = true });
        var depots = database.Set<TextSchema.Depot>();
        await depots.InsertAsync(Depot(0)).AsTask().WaitAsync(Bound);

        using (var reader = await HeldRead.StartAsync(database, () => depots.Get(0L)?.Id))
        {
            for (var key = 1; key <= HandingPages * 64; key++)
            {
                await depots.InsertAsync(Depot(key)).AsTask().WaitAsync(Bound);
            }

            await reader.ReleaseAsync();
        }

        var store = TextMetadataTestAccess.UnderWrites(database, parts => parts.Arena.Budget.AfterReadsRoom);
        Assert.True(store.Count >= HandingPages, $"The store keeps {store.Count} arrays at the close, too few for the test to tell anything.");

        await database.CloseAsync();

        Assert.Equal((0, 0), database.Budget.AfterReadsRoom);
    }

    [Fact]
    public async Task Closed_instance_that_is_kept_alive_holds_none_of_the_managed_memory_of_its_root_entries_its_index_and_its_text_table()
    {
        await TestApplication.RunAloneAsync(
            $"{typeof(NothingHeldAfterCloseTests).FullName}.{nameof(Closed_instance_that_is_kept_alive_holds_none_of_the_managed_memory_of_its_parts_measured_where_nothing_else_runs)}", cases: 1);
    }

    // The measurement, which the test above runs in a process of its own and no ordinary run executes (see
    // the class). The figure stands for the managed memory of the root entries, the primary index and the
    // text table, which grows with the entities and the texts. The delivery tail and the retired list are
    // small in an instance with no child and nothing retired, and the figure does not test them; the tail
    // has a test of its own with weak references (ReleasedTransactionsTests).
    [Fact(Explicit = true)]
    public void Closed_instance_that_is_kept_alive_holds_none_of_the_managed_memory_of_its_parts_measured_where_nothing_else_runs()
    {
        var (open, closed, instance) = OpenFillAndClose();
        var gone = HeapBytes();

        Assert.False(instance.IsAlive, "The instance is still reachable after the test let go of it.");
        Assert.True(open - gone >= 4 * Mebibyte, $"The open instance held {open - gone} bytes of managed memory, too few for the test to tell anything.");
        Assert.True(closed - gone < Mebibyte, $"The closed instance holds {closed - gone} bytes of managed memory; open, it held {open - gone}.");
    }

    // In a frame of its own, which alone holds the instance: opens it with the places, measures, closes
    // it and measures again. Returns the two figures and a weak reference to the instance.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Open, long Closed, WeakReference Instance) OpenFillAndClose()
    {
        var database = EngineMaster.OpenAsync(TextSchema.Utf8).GetAwaiter().GetResult();

        Fill(database);

        var open = HeapBytes();

        database.CloseAsync().AsTask().GetAwaiter().GetResult();

        var closed = HeapBytes();

        GC.KeepAlive(database);

        return (open, closed, new WeakReference(database));
    }

    // In a frame of its own, so that no set of the instance is a local of the frame that measures: the
    // places, each with a Region of its own.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(EngineDatabase database)
    {
        var places = database.Set<TextSchema.Place>();

        for (var id = 1; id <= Places; id++)
        {
            OwnThread.Wait(places.InsertAsync(new TextSchema.Place { Id = id, Region = string.Create(CultureInfo.InvariantCulture, $"region {id:D6}"), Label = "label" }));
        }
    }

    // In a frame of its own, so that nothing of the test's frame references a part: writes a place, and
    // returns a weak reference to each part of the instance a test can reach, with its name.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<(string Name, WeakReference Reference)> WriteAndReference(EngineDatabase database)
    {
        var places = database.Set<TextSchema.Place>();
        var place = places.EntityType;
        var growth = Marker();
        var refusal = Marker();

        OwnThread.Wait(places.InsertAsync(new TextSchema.Place { Id = 1, Region = "North", Label = "label" }));
        database.ArmGrowthSwitch(place, growth);
        database.ArmWaitSwitch(refusal);

        return
        [
            ("the set of the class Place", new WeakReference(places)),
            ("the set of Place by name", new WeakReference(database.Set("Place"))),
            ("the set of the class Depot", new WeakReference(database.Set<TextSchema.Depot>())),
            ("the primary index of Place, which keeps the hold of its next growth", new WeakReference(growth)),
            ("the write coordinator, which keeps the hold of the next refused write", new WeakReference(refusal)),
        ];
    }

    // In a frame of its own, as above: a weak reference to each part of a child the test names, with its name.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<(string Name, WeakReference Reference)> ReferenceChild(EngineDatabase child)
    {
        var parts = child.Parts!;
        List<(string Name, WeakReference Reference)> references =
        [
            ("the follower", new WeakReference(child.Follower!)),
            ("the arena", new WeakReference(parts.Arena)),
            ("the text table", new WeakReference(parts.Arena.Texts)),
        ];

        foreach (var table in parts.Tables.InSchemaOrder)
        {
            references.Add(($"the primary index of {table.EntityType.Name}", new WeakReference(PrimaryIndexField.Of(table))));

            foreach (var index in table.Indexes)
            {
                references.Add(($"a secondary index of {table.EntityType.Name}", new WeakReference(index)));
            }
        }

        return references;
    }

    // In a frame of its own, as above: the clock of the positions, which each connection of a child has.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Name, WeakReference Reference) ReferenceClock(EngineDatabase child) =>
        ("the clock of the positions", new WeakReference(child.Parts!.Clock));

    // A full garbage collection finds no reference to a part any more. The thread that completes the close, and the one this
    // test runs on after the open, may still have the parts on their stacks, so the collection is repeated and the thread
    // given back in between. What a timer of the instance holds stays held, since its clocks stand still (StoppedClocks).
    private static async Task ExpectNoneHeldAsync(List<(string Name, WeakReference Reference)> parts)
    {
        string[] held = [];
        await Eventually.HoldsAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            held = [.. parts.Where(part => part.Reference.IsAlive).Select(part => part.Name)];
            return held.Length == 0;
        }, () => $"The closed instance still holds {string.Join("; ", held)}.");
    }

    // An instance whose clocks stand still: a timer that keeps a part for some time after the close keeps it for good.
    private static EngineTestInputs StoppedClocks(ControlledTime? clock = null, ControlledTime? delivery = null, Action? following = null)
    {
        var time = clock ?? new ControlledTime();

        return new EngineTestInputs
        {
            OperationTime = time,
            LeadershipTime = time,
            PositionWaitTime = time,
            DeliveryTime = delivery ?? time,
            SilenceTime = time,
            ChildSilenceTime = time,
            MaintenanceTimeProvider = time,
            CheckpointTime = time,
            BeforeChildFollowing = following,
        };
    }

    private static TextSchema.Depot Depot(int key) => new() { Id = key, Area = $"area-{key:D6}" };

    // A delegate of its own that does nothing: it closes over an object made for it, so the compiler does
    // not cache it, and nothing but the part it is given to references it.
    private static Action Marker()
    {
        var owner = new object();

        return () => GC.KeepAlive(owner);
    }

    // The managed memory the process holds once a full garbage collection has run.
    private static long HeapBytes() => GC.GetTotalMemory(forceFullCollection: true);
}
