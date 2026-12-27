using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A key of any kind that an application gave before the end of a reload names the same entity after it: a read that waits
// goes on with its key, and a write that was prepared is sent with it. The children draw the seed of their hashes.
public sealed class KeysOverAReloadTests
{
    public static TheoryData<string, bool> Kinds => new(
        from kind in KeyedType.Names
        from anotherHistory in new[] { false, true }
        select (kind, anotherHistory));

    public static TheoryData<string, int, bool> KindsAtAMoment => new(
        from kind in KeyedType.Names
        from moment in new[] { ReloadMomentEnum.Marked, ReloadMomentEnum.Loading, ReloadMomentEnum.Published }
        from anotherHistory in new[] { false, true }
        select (kind, (int)moment, anotherHistory));

    // While the child was away, one entity changed, one went and one came.
    [Theory]
    [MemberData(nameof(KindsAtAMoment))]
    public async Task Reads_by_a_key_of_every_kind_that_wait_for_a_reload_find_what_the_new_load_holds(string kind, int moment, bool anotherHistory)
    {
        const int changed = 1, gone = 2, come = 3;
        var type = KeyedType.Of(kind);
        await using var nodes = await OpenAsync();
        await type.PutAsync(nodes.Child, changed, value: 1);
        await type.PutAsync(nodes.Child, gone, value: 1);
        await type.ExpectAsync(nodes.Child, (changed, 1), (gone, 1), (come, null));

        using var held = nodes.HoldAt((ReloadMomentEnum)moment);
        var next = await LoseAsync(nodes, anotherHistory);
        await type.PutAsync(next, changed, value: 2);
        await type.PutAsync(next, gone, value: 2);
        await type.DeleteAsync(next, gone);
        await type.PutAsync(next, come, value: 2);
        nodes.Link.Refusing = false;
        await nodes.ReachedAsync((ReloadMomentEnum)moment, held);
        var waiting = new (int Number, long? Value)[] { (changed, 2), (gone, null), (come, 2) }
            .SelectMany(entity => type.Reads(nodes.Child, entity.Number).Select(read => (read.Form, entity.Value, Reading: ReadingThread.Run(read.Read))))
            .ToArray();
        await nodes.WaitingAsync([.. waiting.Select(read => read.Reading)]);
        held.Release();

        foreach (var (form, value, reading) in waiting)
        {
            KeyedType.Expect(form, value, await reading.WaitAsync(Bound));
        }

        await nodes.ReloadedAsync();
        await type.ExpectAsync(nodes.Child, (changed, 2), (gone, null), (come, 2));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_batch_and_an_update_prepared_before_a_reload_and_a_repeated_delete_write_by_a_key_of_every_kind_after_it(string kind, bool anotherHistory)
    {
        var type = KeyedType.Of(kind);
        await using var nodes = await OpenAsync();
        var child = nodes.Child;
        foreach (var number in Enumerable.Range(1, 5))
        {
            await type.PutAsync(child, number, value: 1);
        }

        var deleted = await type.DeleteAsync(child, 1);
        var batch = type.Prepare(child, inserted: 6, upserted: 2, deleted: 3, value: 2);
        var (byClass, byName) = (type.PrepareUpdate(child, 4, byName: false, value: 2), type.PrepareUpdate(child, 5, byName: true, value: 2));

        var next = await LoseAsync(nodes, anotherHistory);
        foreach (var number in Enumerable.Range(2, 4))
        {
            await type.PutAsync(next, number, value: 1);
        }

        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();

        if (anotherHistory)
        {
            await ErrorAsync(type.DeleteAsync(child, 1, deleted.OperationId), LatticeErrorEnum.HistoryMismatch);
        }
        else
        {
            Assert.Equal(deleted, await type.DeleteAsync(child, 1, deleted.OperationId));
        }

        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await byClass.CommitAsync().AsTask().WaitAsync(Bound);
        await byName.CommitAsync().AsTask().WaitAsync(Bound);
        foreach (var node in new[] { next, child })
        {
            await type.ExpectAsync(node, (1, null), (2, 2), (3, null), (4, 2), (5, 2), (6, 2));
        }
    }

    // The child has lost its master and needs a load from the one returned, which it does not reach yet.
    private static async Task<EngineDatabase> LoseAsync(ReloadingNodes nodes, bool anotherHistory)
    {
        if (anotherHistory)
        {
            nodes.TakeOver(await nodes.OpenMasterAsync(round: 7), round: 7);
        }
        else
        {
            await nodes.LoseTooMuchAsync(back: false);
        }

        return nodes.Master;
    }

    private static Task<ReloadingNodes> OpenAsync() => ReloadingNodes.OpenAsync(new ReloadSetup { Schema = KeyedSchema.Schema });
}
