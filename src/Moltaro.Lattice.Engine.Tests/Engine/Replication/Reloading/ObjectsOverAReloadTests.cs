using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.ReloadSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// What an application holds of its database stays usable when a child loads that database again: it never opens the child
// anew and never asks for an object twice.
public sealed class ObjectsOverAReloadTests
{
    [Fact]
    public async Task Everything_an_application_got_before_a_reload_works_after_it()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        await WriteNoteAsync(nodes.Master, 1);
        await Eventually.AtAsync(child, nodes.Master.Position);

        var (schema, locks, entries, records, notes) = (child.Schema, child.Locks, child.Set<Entry>(), child.Set("Entry"), child.Set<Note>());
        var reads = new EntryReads(child);
        var batch = child.CreateWriteBatch();
        batch.Insert(new Note { Id = 2 });
        var update = notes.CreateUpdate(1L);
        update.Assign("Text", "changed");
        var record = new LatticeRecord(child.Set("Note").EntityType) { ["Id"] = 3L, ["Text"] = "by name" };

        // Neither has been enumerated yet.
        var all = entries.Enumerate();
        var found = entries.Index("ByArea").Find(IndexKey.Equal(Area));

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        await reads.ExpectRoundAsync(2);
        Assert.Equal(Entries, await OwnThread.Run(() => all.Count(entry => RoundOf(entry) == 2)).WaitAsync(Bound));
        Assert.Equal(Entries, await OwnThread.Run(() => found.Count(entry => RoundOf(entry) == 2)).WaitAsync(Bound));
        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await update.CommitAsync().AsTask().WaitAsync(Bound);
        await child.Set("Note").InsertAsync(record).AsTask().WaitAsync(Bound);
        await nodes.ExpectNotesAsync(nodes.Master, 1, 2, 3);
        Assert.Equal("changed", notes.Get(1L)!.Text);
        await using var held = await locks.AcquireExclusiveAsync("after").AsTask().WaitAsync(Bound);
        Assert.Same(schema, child.Schema);
        Assert.Same(entries, child.Set<Entry>());
        Assert.Same(records, child.Set("Entry"));
        Assert.Same(locks, child.Locks);
    }

    // The set of the notes is asked for the first time.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task The_schema_a_set_an_index_a_batch_and_an_update_are_given_during_a_reload_and_work_after_it(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        await WriteNoteAsync(nodes.Master, 1);
        await Eventually.AtAsync(child, nodes.Master.Position);
        var (schema, entries) = (child.Schema, child.Set<Entry>());
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        var (reads, batch, update) = await OwnThread.Run(() =>
        {
            Assert.Same(schema, child.Schema);
            Assert.Same(entries, child.Set<Entry>());
            var prepared = child.CreateWriteBatch();
            prepared.Insert(new Note { Id = 2 });
            prepared.Upsert(new LatticeRecord(child.Set("Note").EntityType) { ["Id"] = 3L, ["Text"] = "by name" });
            var change = child.Set<Note>().CreateUpdate(1L);
            change.Assign("Text", "changed");
            return (new EntryReads(child), prepared, change);
        }).WaitAsync(Bound);
        Assert.Equal(0, nodes.ReadTime.LiveTimers);
        Assert.False(held.HasContinued);

        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await update.CommitAsync().AsTask().WaitAsync(Bound);
        await nodes.ExpectNotesAsync(nodes.Master, 1, 2, 3);
        Assert.Equal("changed", child.Set<Note>().Get(1L)!.Text);
    }

    // A set matches the type of a view with its entity type at the first view of that type, which here waits for the reload.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_view_type_that_is_used_for_the_first_time_during_a_reload_shows_the_new_load_and_every_later_one(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        var viewing = reads.Begin("view by class");
        await nodes.WaitingAsync([viewing], new LatticeDatabaseOptions().ReloadReadTimeout);

        held.Release();
        EntryReads.ExpectRound("view by class", 2, await viewing.WaitAsync(Bound));
        await nodes.ReloadedAsync();
        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync(2);
        EntryReads.ExpectRound("view by class", 3, await reads.ReadAsync("view by class"));
    }

    // An application may drop an enumerator without a Dispose, or keep it for as long as it runs.
    [Fact]
    public async Task What_an_application_keeps_of_the_time_before_a_reload_keeps_nothing_of_the_old_load_alive()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var kept = Keep(nodes.Child);
        var load = LoadProbe.Weak(nodes.Child);

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        ConnectionProbe.ExpectCollected(load);
        GC.KeepAlive(kept);
    }

    // Every object an application can hold, the enumerators each after its first step.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<object> Keep(EngineDatabase child)
    {
        var reads = new EntryReads(child);
        var batch = child.CreateWriteBatch();
        batch.Insert(new Note { Id = 2 });
        var kept = new List<object> { reads, batch, child.Schema, child.Set<Note>().CreateUpdate(1L), child.Set<Entry>().Enumerate() };
        foreach (var kind in EntryReads.LazyKinds)
        {
            var steps = reads.Start(kind);
            Assert.True(steps.MoveNext());
            kept.Add(steps);
        }

        return kept;
    }
}
